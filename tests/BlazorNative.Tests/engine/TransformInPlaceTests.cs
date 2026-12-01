using System.Globalization;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Vulkan;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// Transform changes without repaint (Performance-Plan.md P18): a restyle or animation frame that changes only transforms
/// rewrites the display list's matrices and the renderer's entries in place. Each case runs two views of one page, changed
/// alike, one with <see cref="DocumentView.TransformsInPlace"/> and one painting as before: their matrices are the same
/// exactly, they hit the same elements, and the first, drawn through one renderer kept across the steps, draws the frame a
/// fresh renderer draws of the second, exactly on lavapipe.
/// </summary>
[Collection(TextPorts.Collection)]
public class TransformInPlaceTests(ITestOutputHelper output)
{
    private sealed class Pair : IDisposable
    {
        public readonly DocumentView InPlace, Repainting;
        private readonly int _width, _height, _hitStep;
        private readonly UiDevice _device;
        private readonly UiRenderer _renderer;
        private readonly UiOffscreen _target;
        private int _step;

        /// <summary>Updates that rewrote transforms in place, and frames whose renderer rewrote its entries in place.</summary>
        public int Transformed, RewrittenByRenderer;

        /// <summary>Where hits and pixels are compared, when the views differ elsewhere (a demo's measured times); else everywhere, with the commands.</summary>
        public PixelRect? Region;

        public Pair(DocumentView inPlace, DocumentView repainting, int width, int height, int hitStep, ITestOutputHelper output)
        {
            (InPlace, Repainting, _width, _height, _hitStep) = (inPlace, repainting, width, height, hitStep);
            Assert.True(inPlace.TransformsInPlace, "on by default");
            repainting.TransformsInPlace = false;
            (_device, string problem) = RenderTests.Device.Value;
            if (_device == null)
            {
                output.WriteLine($"no Vulkan: {problem}");
                return;
            }
            _renderer = new UiRenderer(_device, RenderTests.Glyphs.Value, inPlace.Layout.Images);
            _target = new UiOffscreen(_device, inPlace.List.Width, inPlace.List.Height);
            _renderer.SetDisplayList(inPlace.List);
            _target.Render(_renderer);
        }

        /// <summary>Applies <paramref name="change"/> to both views, updates them, and compares them.</summary>
        public ViewChange Change(string what, Action<DocumentView> change, ViewChange? expected = null)
        {
            change(InPlace);
            change(Repainting);
            ViewChange mine = InPlace.Update(_width, _height), theirs = Repainting.Update(_width, _height);
            return Compare(what, mine, theirs, expected);
        }

        public ViewChange Compare(string what, ViewChange mine, ViewChange theirs, ViewChange? expected = null)
        {
            string at = $"step {++_step}, {what} ({mine}, {theirs})";
            if (expected is { } e)
                Assert.True(e == mine, $"{at}: {mine}, expected {e}");
            if (mine == ViewChange.Transformed)
            {
                Transformed++;
                Assert.True(theirs == ViewChange.Repainted, $"{at}: the other view {theirs}");
            }
            Assert.True(Repainting.List.Transforms.SequenceEqual(InPlace.List.Transforms), $"{at}: the matrices differ");
            Assert.True(Region != null || Repainting.List.Commands.Count == InPlace.List.Commands.Count, $"{at}: {InPlace.List.Commands.Count} commands, {Repainting.List.Commands.Count} repainted");
            Assert.True(Hits(Repainting) == Hits(InPlace), $"{at}: the hits differ");
            if (_device == null)
                return mine;
            _renderer.SetDisplayList(InPlace.List);
            uint[] drawn = _target.Render(_renderer).ToArray();
            if (mine == ViewChange.Transformed && _renderer.TransformsRewritten >= 0)
                RewrittenByRenderer++;
            uint[] expectedFrame = RenderTests.Frame(_device, Repainting.List, Repainting.Layout.Images, movesAs: _renderer);
            PixelRect r = Region ?? new PixelRect(0, 0, _target.Width, _target.Height);
            int differ = 0;
            for (int y = Math.Max(r.Y, 0); y < Math.Min(r.Bottom, _target.Height); y++)
            {
                for (int x = Math.Max(r.X, 0); x < Math.Min(r.Right, _target.Width); x++)
                    differ += drawn[y * _target.Width + x] != expectedFrame[y * _target.Width + x] ? 1 : 0;
            }
            Assert.True(differ == 0, $"{at}: {differ} pixels differ");
            return mine;
        }

        /// <summary>
        /// Waits for the renderer kept across the steps to settle the text it sampled under moving transforms, and compares
        /// its frame with a fresh renderer's, which places all text through its matrix.
        /// </summary>
        public void Settle()
        {
            if (_device == null)
                return;
            Assert.InRange(_renderer.SettleMilliseconds, 0, UiRenderer.SettleDelayMilliseconds);
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (!_renderer.Settle())
            {
                Assert.True(waited.ElapsedMilliseconds < 10 * UiRenderer.SettleDelayMilliseconds, "never settled");
                Thread.Sleep(5);
            }
            Assert.Equal(-1, _renderer.SettleMilliseconds);
            uint[] drawn = _target.Render(_renderer).ToArray();
            Assert.True(drawn.SequenceEqual(RenderTests.Frame(_device, Repainting.List, Repainting.Layout.Images)), "the settled frame differs");
        }

        /// <summary>The element and part hit at every <see cref="_hitStep"/>th pixel, by element index in document order.</summary>
        private string Hits(DocumentView view)
        {
            var index = new Dictionary<Element, int>();
            foreach (var e in StyleTests.Elements(view.Document.DocumentElement!, "html:0"))
                index[e.Element] = index.Count;
            var hits = new System.Text.StringBuilder();
            PixelRect r = Region ?? new PixelRect(0, 0, _width, _height);
            for (int y = r.Y; y < r.Bottom; y += _hitStep)
            {
                for (int x = r.X; x < r.Right; x += _hitStep)
                {
                    HitResult hit = view.List.HitTest(x, y);
                    hits.Append(hit.Element == null ? "-" : index[hit.Element].ToString(CultureInfo.InvariantCulture)).Append(hit.Part == HitPart.Text ? "t " : " ");
                }
                hits.AppendLine();
            }
            return hits.ToString();
        }

        public void Dispose()
        {
            _target?.Dispose();
            _renderer?.Dispose();
        }
    }

    private static void Style(DocumentView view, string id, string declarations)
        => view.Document.GetElementById(id)!.SetAttribute(view.Document.Atoms.Intern("style"), declarations);

    /// <summary>
    /// The reference pages with transforms: every transformed element turned, moved, skewed, scaled (uniformly too, whose
    /// text the renderer places through the matrix) and given another origin, step by step, then one taken to none and back.
    /// </summary>
    [Theory]
    [InlineData("11-transforms")]
    [InlineData("26-trig")]
    public void ReferencePagesTransformedInPlaceDrawAndHitAsARepaint(string page)
    {
        (DocumentView view, float width, float height) = IncrementalTests.View(page);
        (DocumentView repainting, _, _) = IncrementalTests.View(page);
        using var pair = new Pair(view, repainting, (int)width, (int)height, 4, output);
        int style = view.Document.Atoms.Intern("style");
        List<int> transformed = StyleTests.Elements(view.Document.DocumentElement!, "html:0").Select((e, i) => (e.Element, i))
            .Where(p => p.Element.Style!.Transform.Kind == Css.CssValueKind.Transform && view.Layout.BoxFor(p.Element) != null).Select(p => p.i).ToList();
        Assert.True(transformed.Count >= 5, $"{transformed.Count} transformed boxes");
        var own = new Dictionary<Element, string>();
        string[] transforms =
        [
            "rotate({0}deg)", "translate({0}px, -3px) rotate(-{0}deg)", "skewX({0}deg) translateY(4px)", "scale(1.{0})",
            "matrix(0.9, 0.1, -0.1, 0.9, {0}, 2) rotate(2deg)", "rotate({0}deg) scale(0.8, 1.1)",
        ];
        for (int step = 0; step < transforms.Length; step++)
        {
            string origin = step == 4 ? "; transform-origin: 10% 90%" : "";
            pair.Change($"transforms {transforms[step]}", v => Each(v, (e, i) => "transform: " + string.Format(CultureInfo.InvariantCulture, transforms[step], 3 + i % 7 + step) + origin));
        }
        pair.Change("an origin alone", v => Each(v, (e, i) => "transform: " + string.Format(CultureInfo.InvariantCulture, transforms[^1], 3 + i % 7 + transforms.Length - 1) + "; transform-origin: 0 0"),
            ViewChange.Transformed);
        pair.Change("one to none", v => Each(v, (e, i) => i == 0 ? "transform: none" : null), ViewChange.Repainted);
        pair.Change("and back", v => Each(v, (e, i) => i == 0 ? "transform: rotate(7deg)" : null), ViewChange.Repainted);
        pair.Change("and turned again", v => Each(v, (e, i) => i == 0 ? "transform: rotate(9deg)" : null), ViewChange.Transformed);
        output.WriteLine($"{page}: {transformed.Count} transformed boxes; {pair.Transformed} updates in place, {pair.RewrittenByRenderer} of them in place in the renderer");
        Assert.True(pair.Transformed >= 6, $"{pair.Transformed} updates in place");
        Assert.True(RenderTests.Device.Value.Device == null || pair.RewrittenByRenderer >= 3, $"{pair.RewrittenByRenderer} in place in the renderer");

        // Each transformed element's style attribute: its own declarations, then the step's (null: unchanged).
        void Each(DocumentView v, Func<Element, int, string> declarations)
        {
            List<Element> elements = StyleTests.Elements(v.Document.DocumentElement!, "html:0").Select(e => e.Element).ToList();
            for (int i = 0; i < transformed.Count; i++)
            {
                Element element = elements[transformed[i]];
                if (declarations(element, i) is not { } text)
                    continue;
                if (!own.TryGetValue(element, out string declared))
                    own[element] = declared = element.GetAttribute(style) is { Length: > 0 } s ? s + "; " : "";
                element.SetAttribute(style, declared + text);
            }
        }
    }

    private const string Nested = """
        <!DOCTYPE html>
        <html><head><style>
        body { margin: 0; font-family: sans-serif; font-size: 13px; }
        #outer { position: relative; margin: 20px; width: 320px; padding: 8px; background-color: #eeeeff; transform: rotate(3deg); }
        #inner { width: 140px; padding: 4px; background-color: #ffcc99; border: 2px solid #996633; transform: translateX(20px); }
        #deep { width: 60px; height: 20px; background-color: #3399cc; box-shadow: 0 2px 6px #000000; transform: rotate(10deg); }
        #box { height: 90px; overflow: auto; border: 1px solid #888888; }
        #box h4 { position: sticky; top: 0; margin: 0; background-color: #ffffee; }
        #box p { margin: 0; height: 22px; border-bottom: 1px solid #cccccc; }
        #turned { transform: rotate(-5deg); background-color: #ccffcc; }
        #scaled { width: 100px; transform: scale(1.5); transform-origin: 0 0; }
        #menu { transform: translate(10px, 4px); }
        #dim { opacity: 0.6; background-color: #cc3366; color: #ffffff; transform: skewX(5deg); }
        #abs { position: absolute; left: 330px; top: 30px; width: 40px; height: 40px; background-color: #9900cc; transform: rotate(20deg); }
        #span { transform: rotate(10deg); background-color: #ffff00; }
        </style></head><body>
        <div id="outer">
          <div id="inner">inner <span id="span">span</span><div id="deep">deep</div></div>
          <div id="box"><h4>Sticky in the box</h4><p>one</p><p id="turned">turned in the clip</p><p>three</p><p>four</p><p>five</p><p>six</p></div>
          <div id="scaled">scaled text</div>
          <div id="menu"><select id="pick"><option>One</option><option>Two</option><option>Three</option></select></div>
          <div id="dim">translucent</div>
          <div id="abs"></div>
        </div>
        <p>after</p>
        </body></html>
        """;

    /// <summary>
    /// Nested transforms (an ancestor's change recomposes its descendants'), a sticky heading and a turned row in a scroller
    /// under a transform, text under a uniform scale, an open select inside a transformed box, a translucent layer, an
    /// absolute box, an inline element's transform (no box of its own to rewrite: painted), to none and back, and a
    /// running transition of a transform.
    /// </summary>
    [Fact]
    public void NestedTransformsClipsStickyAndTransitionsDrawAndHitAsARepaint()
    {
        long now = 0;
        (_, DocumentView view) = HitTestTests.Page(Nested, v => v.Animations.Clock = () => now);
        (_, DocumentView repainting) = HitTestTests.Page(Nested, v => v.Animations.Clock = () => now);
        using var pair = new Pair(view, repainting, 400, 300, 3, output);
        var interactions = new Dictionary<DocumentView, Interaction> { [view] = new Interaction(view, view.Style), [repainting] = new Interaction(repainting, repainting.Style) };

        pair.Change("the outer box turned", v => Style(v, "outer", "transform: rotate(6deg)"), ViewChange.Transformed);
        Assert.Equal(8, view.TransformsRewritten);                  // outer and the seven boxes' transforms inside it
        pair.Change("inner and deep together", v =>
        {
            Style(v, "inner", "transform: translate(30px, 5px) rotate(-4deg)");
            Style(v, "deep", "transform: rotate(25deg) scale(0.9)");
        }, ViewChange.Transformed);
        Assert.Equal(2, view.TransformsRewritten);
        pair.Change("the outer origin", v => Style(v, "outer", "transform: rotate(6deg); transform-origin: 0 0"), ViewChange.Transformed);
        pair.Change("the scroller scrolled", v => v.Scroll.ScrollTo(v.Document.GetElementById("box")!, 0, 30), ViewChange.Repainted);
        pair.Change("the row in the clip turned", v => Style(v, "turned", "transform: rotate(8deg) translateX(40px)"), ViewChange.Transformed);
        pair.Change("scaled text scaled more", v => Style(v, "scaled", "transform: scale(2)"), ViewChange.Transformed);
        pair.Change("scaled text turned", v => Style(v, "scaled", "transform: rotate(5deg) scale(1.2)"), ViewChange.Transformed);
        pair.Change("scaled text scaled again", v => Style(v, "scaled", "transform: scale(1.25)"), ViewChange.Transformed);
        pair.Change("the select opened", v =>
        {
            Assert.True(v.TryGetClientRect(v.Document.GetElementById("pick")!, out LayoutRect pick));
            (int x, int y) = ((pick.X + pick.Width / 2) / 64, (pick.Y + pick.Height / 2) / 64);
            interactions[v].PointerDown(Interaction.PrimaryButton, x, y);
            interactions[v].PointerUp(Interaction.PrimaryButton, x, y);
            Assert.NotNull(interactions[v].OpenedSelect);
        });
        pair.Change("its box moved under the open list", v => Style(v, "menu", "transform: translate(40px, 10px) rotate(-3deg)"), ViewChange.Transformed);
        pair.Change("the translucent layer skewed", v => Style(v, "dim", "transform: skewX(-12deg)"), ViewChange.Transformed);
        pair.Change("the absolute box turned", v => Style(v, "abs", "transform: rotate(-40deg)"), ViewChange.Transformed);
        pair.Change("an inline element's transform", v => Style(v, "span", "transform: rotate(30deg)"), ViewChange.Repainted);
        pair.Change("the outer box to none", v => Style(v, "outer", "transform: none"), ViewChange.Repainted);
        pair.Change("and back", v => Style(v, "outer", "transform: rotate(-2deg)"), ViewChange.Repainted);
        pair.Change("and turned again", v => Style(v, "outer", "transform: rotate(2deg)"), ViewChange.Transformed);
        pair.Change("a transition set", v => Style(v, "inner", "transition: transform 1s linear; transform: translate(30px, 5px) rotate(-4deg)"));
        // Shown from where it was: nothing to rewrite yet.
        pair.Change("and started", v => Style(v, "inner", "transition: transform 1s linear; transform: translate(-10px, 15px) rotate(20deg)"), ViewChange.None);
        int before = pair.RewrittenByRenderer;
        for (int frame = 1; frame <= 4; frame++)
        {
            now = frame * 200;
            pair.Change($"transition frame {frame}", _ => { }, ViewChange.Transformed);
        }
        now = 1200;
        pair.Change("transition ended", _ => { });
        output.WriteLine($"{pair.Transformed} updates in place, {pair.RewrittenByRenderer} of them in place in the renderer");
        // A transform's first change places its text under the new matrix; the next, in the following frame, finds it moving
        // and samples the text; the frames after are rewritten in place.
        Assert.True(RenderTests.Device.Value.Device == null || pair.RewrittenByRenderer - before == 2,
            $"{pair.RewrittenByRenderer - before} of the transition's frames in place in the renderer");
        pair.Settle();
    }

    /// <summary>
    /// One of many transformed rows changed: nothing painted or classified, only its entry and its child's rewritten, in the
    /// list and in the renderer, with nothing allocated once warm; the pointer then finds the row where it went.
    /// </summary>
    [Fact]
    public void ATransformOnlyChangePaintsNothingAndRewritesOnlyItsEntries()
    {
        var markup = new System.Text.StringBuilder("""
            <!DOCTYPE html><html><head><style>
            body { margin: 0; } .row { width: 60px; height: 8px; margin: 2px; background-color: #336699; transform: translateX(10px); }
            .row i { display: block; width: 8px; height: 6px; background-color: #ff0000; transform: rotate(5deg); }
            </style></head><body>
            """);
        for (int i = 0; i < 20; i++)
            markup.Append(CultureInfo.InvariantCulture, $"<div class=\"row\" id=\"r{i}\"><i></i></div>");
        (Document document, DocumentView view) = HitTestTests.Page(markup.Append("</body></html>").ToString());
        Element row = document.GetElementById("r7")!;
        Assert.Equal(40, view.List.Transforms.Count);
        (UiDevice device, _) = RenderTests.Device.Value;
        using UiRenderer renderer = device != null ? new UiRenderer(device, RenderTests.Glyphs.Value) : null;
        renderer?.SetDisplayList(view.List);
        renderer?.BuildInstances();
        int painted = view.List.Painted, commands = view.List.Commands.Count;
        Assert.NotSame(row, view.List.HitTest(230, 76).Element);
        long allocated = 0;
        for (int i = 0; i < 8; i++)
        {
            Style(view, "r7", i % 2 == 0 ? "transform: translateX(200px)" : "transform: translateX(210px)");
            long before = GC.GetAllocatedBytesForCurrentThread();
            ViewChange change = view.Update(400, 300);
            renderer?.SetDisplayList(view.List);
            renderer?.BuildInstances();
            if (i >= 4)
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(ViewChange.Transformed, change);
            Assert.Equal(2, view.TransformsRewritten);              // the row's and its child's
            Assert.Equal(0, view.BoxesClassified);
            Assert.Equal(0, view.PaintBytes);
            if (renderer != null)
                Assert.Equal(2, renderer.TransformsRewritten);
        }
        Assert.Equal(painted, view.List.Painted);
        Assert.Equal(commands, view.List.Commands.Count);
        Assert.Equal(0, allocated);
        Assert.Same(row, view.List.HitTest(230, 76).Element);     // row 7, moved 200 px along
        Style(view, "r7", "transform: translateX(210px); background-color: #00ff00");
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Assert.Equal(painted + 1, view.List.Painted);
    }

    /// <summary>
    /// UiDemo's pointer scenario at 2,000 arrows, by pure CSS and by inline styles: each move turns every arrow (and moves
    /// the cursor's dot) in place, as a repainting demo shows it.
    /// </summary>
    [Fact]
    public void PointerMovesTurnTheArrowsInPlaceAsARepaintDoes()
    {
        using var demo = new UiDemoTests.Demo();
        using var reference = new UiDemoTests.Demo();
        foreach (UiDemoTests.Demo d in new[] { demo, reference })
        {
            d.Click(d.Id("tab-tests"));
            d.Click(d.Id("scenario-pointer"));
            Element count = d.Id("ptr-count");
            d.Interaction.Focus(count, visible: true);
            d.Press(UiKey.End);
            while (count.Control!.Value.Length > 0)
                d.Press(UiKey.Backspace);
            foreach (char c in "2000")
                d.Interaction.KeyDown(UiKey.Other, UiModifiers.None, c);
            d.Press(UiKey.Enter);
            d.Frame();
            d.Frame();
        }
        Assert.Equal(2000, demo.Class("ptrarrow").Count());
        using var pair = new Pair(demo.View, reference.View, demo.Width, demo.Height, 8, output);
        foreach (string mode in new[] { "ptr-css", "ptr-inline" })
        {
            int before = pair.Transformed;
            foreach (UiDemoTests.Demo d in new[] { demo, reference })
            {
                d.Click(d.Id(mode));
                d.Interaction.Focus(d.Id("ptrarea"), visible: true);       // scrolled into view
                d.Frame();
            }
            Assert.True(demo.View.TryGetClientRect(demo.Id("ptrarea"), out LayoutRect area));
            pair.Region = new PixelRect(area.X / 64, area.Y / 64, area.Width / 64, area.Height / 64);     // the figures above show measured times
            Assert.True(pair.Region.Value.Y >= 0 && pair.Region.Value.Bottom <= demo.Height, $"the area at {pair.Region}");
            for (int move = 0; move < 8; move++)
            {
                Assert.True(demo.View.TryGetClientRect(demo.Id("ptrfield"), out LayoutRect field));
                int c = (move * 7 + 3) % UiDemo.TestPointer.ZoneColumns, r = (move * 5 + 1) % UiDemo.TestPointer.ZoneRows;
                (int x, int y) = ((int)(field.X / 64.0 + (c + 0.5) / UiDemo.TestPointer.ZoneColumns * field.Width / 64.0),
                    (int)(field.Y / 64.0 + (r + 0.5) / UiDemo.TestPointer.ZoneRows * field.Height / 64.0));
                foreach (UiDemoTests.Demo d in new[] { demo, reference })
                {
                    d.Razor.Pump();
                    d.Interaction.PointerMove(x, y);
                }
                pair.Compare($"{mode}, move {move}", demo.View.Update(demo.Width, demo.Height), reference.View.Update(reference.Width, reference.Height));
            }
            output.WriteLine($"{mode}: {pair.Transformed - before} of 8 moves in place");
            Assert.True(pair.Transformed - before >= 6, $"{mode}: {pair.Transformed - before} of 8 moves in place");
        }
    }
}
