using System.Globalization;
using BlazorNative.Canvas;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Paint;

namespace BlazorNative.Tests;

/// <summary>
/// The canvas's 2D context (Web-Pages-Plan.md WE23): each operation's pixels, read back as script reads them, and the
/// element showing its bitmap. The reference pages (73–75) are drawn by <see cref="CanvasScript"/> and compared with
/// Chromium by the render tests.
/// </summary>
[Collection(TextPorts.Collection)]
public class CanvasTests
{
    private static (CanvasBitmap Bitmap, Canvas2D Context) Make(int width = 20, int height = 20)
    {
        var bitmap = new CanvasBitmap(width, height);
        return (bitmap, new Canvas2D(bitmap) { Fonts = () => TextPorts.Vendored });
    }

    private static uint Pixel(CanvasBitmap bitmap, int x, int y)
    {
        var straight = new byte[4];
        bitmap.GetImageData(x, y, 1, 1, straight);
        return (uint)straight[0] << 24 | (uint)straight[1] << 16 | (uint)straight[2] << 8 | straight[3];
    }

    [Fact]
    public void ANewBitmapIsTransparentBlackAndFillRectCoversWholePixels()
    {
        (CanvasBitmap bitmap, Canvas2D ctx) = Make();
        Assert.Equal(0u, Pixel(bitmap, 5, 5));
        ctx.FillStyle = new CanvasColor(0xFF0000FF);
        ctx.FillRect(2, 2, 5, 5);
        Assert.Equal(0xFF0000FFu, Pixel(bitmap, 2, 2));
        Assert.Equal(0xFF0000FFu, Pixel(bitmap, 6, 6));
        Assert.Equal(0u, Pixel(bitmap, 7, 7));
        Assert.Equal(0u, Pixel(bitmap, 1, 1));
    }

    [Fact]
    public void AHalfCoveredPixelIsHalfTheColour()
    {
        (CanvasBitmap bitmap, Canvas2D ctx) = Make();
        ctx.FillStyle = new CanvasColor(0x0000FFFF);
        ctx.FillRect(2.5f, 2, 5, 5);
        uint edge = Pixel(bitmap, 2, 3);
        Assert.Equal(0x0000FFu, edge >> 8);
        Assert.InRange((int)(edge & 0xFF), 126, 129);
    }

    [Fact]
    public void SaveAndRestoreKeepTheStateButNotThePath()
    {
        (CanvasBitmap _, Canvas2D ctx) = Make();
        ctx.FillStyle = new CanvasColor(0x112233FF);
        ctx.LineWidth = 4;
        ctx.Translate(5, 5);
        ctx.Save();
        ctx.FillStyle = new CanvasColor(0xFFFFFFFF);
        ctx.LineWidth = 9;
        ctx.Rotate(1);
        ctx.Path.MoveTo(1, 1);
        ctx.Restore();
        Assert.Equal(0x112233FFu, ((CanvasColor)ctx.FillStyle).Rgba);
        Assert.Equal(4, ctx.LineWidth);
        Assert.Equal(Affine.Translation(5, 5), ctx.Transform);
        Assert.False(ctx.Path.IsEmpty);
        ctx.Restore();                                      // an empty stack: nothing
        Assert.Equal(4, ctx.LineWidth);
    }

    [Fact]
    public void TheTransformPlacesShapes()
    {
        (CanvasBitmap bitmap, Canvas2D ctx) = Make();
        ctx.FillStyle = new CanvasColor(0x00FF00FF);
        ctx.Translate(10, 0);
        ctx.Scale(2, 2);
        ctx.FillRect(0, 0, 2, 2);
        Assert.Equal(0x00FF00FFu, Pixel(bitmap, 13, 3));
        Assert.Equal(0u, Pixel(bitmap, 9, 1));
        Assert.Equal(0u, Pixel(bitmap, 14, 4));
    }

    [Fact]
    public void ArcsFillCirclesAndEvenOddCutsHoles()
    {
        (CanvasBitmap bitmap, Canvas2D ctx) = Make(40, 40);
        ctx.FillStyle = new CanvasColor(0x000000FF);
        ctx.Path.Arc(20, 20, 15, 0, 2 * MathF.PI, false);
        ctx.Path.Arc(20, 20, 6, 0, 2 * MathF.PI, false);
        ctx.Fill(evenOdd: true);
        Assert.Equal(0u, Pixel(bitmap, 20, 20) & 0xFF);         // the hole
        Assert.Equal(255u, Pixel(bitmap, 20, 10) & 0xFF);       // the ring
        Assert.Equal(0u, Pixel(bitmap, 2, 2) & 0xFF);
        Assert.True(ctx.IsPointInPath(null, 20, 10, evenOdd: true));
        Assert.False(ctx.IsPointInPath(null, 20, 20, evenOdd: true));
        Assert.True(ctx.IsPointInPath(null, 20, 20));
    }

    [Fact]
    public void AStrokeIsCentredOnThePathAndDashesLeaveGaps()
    {
        (CanvasBitmap bitmap, Canvas2D ctx) = Make(40, 20);
        ctx.StrokeStyle = new CanvasColor(0x000000FF);
        ctx.LineWidth = 4;
        ctx.Path.MoveTo(0, 10);
        ctx.Path.LineTo(40, 10);
        ctx.Stroke();
        Assert.Equal(255u, Pixel(bitmap, 5, 8) & 0xFF);
        Assert.Equal(255u, Pixel(bitmap, 5, 11) & 0xFF);
        Assert.Equal(0u, Pixel(bitmap, 5, 12) & 0xFF);
        Assert.True(ctx.IsPointInStroke(null, 5, 9));
        Assert.False(ctx.IsPointInStroke(null, 5, 15));

        (bitmap, ctx) = Make(40, 20);
        ctx.LineWidth = 2;
        ctx.SetLineDash([5, 5]);
        ctx.Path.MoveTo(0, 10);
        ctx.Path.LineTo(40, 10);
        ctx.Stroke();
        Assert.Equal(255u, Pixel(bitmap, 2, 10) & 0xFF);
        Assert.Equal(0u, Pixel(bitmap, 7, 10) & 0xFF);
        Assert.Equal(255u, Pixel(bitmap, 12, 10) & 0xFF);
    }

    [Fact]
    public void ClippingLimitsDrawingAndRestoreLiftsIt()
    {
        (CanvasBitmap bitmap, Canvas2D ctx) = Make();
        ctx.Save();
        ctx.Path.Rect(0, 0, 10, 20);
        ctx.Clip();
        ctx.FillRect(0, 0, 20, 20);
        Assert.Equal(255u, Pixel(bitmap, 5, 5) & 0xFF);
        Assert.Equal(0u, Pixel(bitmap, 15, 5) & 0xFF);
        ctx.Restore();
        ctx.FillRect(0, 0, 20, 20);
        Assert.Equal(255u, Pixel(bitmap, 15, 5) & 0xFF);
    }

    [Fact]
    public void CompositingOperatorsFollowPorterDuff()
    {
        (CanvasBitmap bitmap, Canvas2D ctx) = Make();
        ctx.FillStyle = new CanvasColor(0xFF0000FF);
        ctx.FillRect(0, 0, 10, 10);
        ctx.GlobalCompositeOperation = CanvasComposite.DestinationOut;
        ctx.FillRect(5, 0, 10, 10);
        Assert.Equal(0xFF0000FFu, Pixel(bitmap, 2, 2));
        Assert.Equal(0u, Pixel(bitmap, 7, 2));
        // copy replaces everything inside the clip, the shape's outside too.
        ctx.GlobalCompositeOperation = CanvasComposite.Copy;
        ctx.FillStyle = new CanvasColor(0x0000FFFF);
        ctx.FillRect(15, 15, 2, 2);
        Assert.Equal(0u, Pixel(bitmap, 2, 2));
        Assert.Equal(0x0000FFFFu, Pixel(bitmap, 15, 15));
        // globalAlpha scales the source.
        ctx.GlobalCompositeOperation = CanvasComposite.SourceOver;
        ctx.GlobalAlpha = 0.5f;
        ctx.FillStyle = new CanvasColor(0x00FF00FF);
        ctx.FillRect(0, 0, 4, 4);
        Assert.InRange((int)(Pixel(bitmap, 1, 1) & 0xFF), 127, 128);
    }

    [Fact]
    public void ImageDataRoundTripsStraightColours()
    {
        (CanvasBitmap bitmap, Canvas2D ctx) = Make();
        byte[] data = [255, 0, 0, 255, 0, 0, 255, 128, 10, 20, 30, 0, 200, 100, 50, 255];
        bitmap.PutImageData(data, 2, 2, 3, 4, 0, 0, 2, 2);
        Assert.Equal(0xFF0000FFu, Pixel(bitmap, 3, 4));
        Assert.Equal(0x0000FF80u, Pixel(bitmap, 4, 4));
        Assert.Equal(0u, Pixel(bitmap, 3, 5));                  // alpha 0: transparent black
        Assert.Equal(0xC86432FFu, Pixel(bitmap, 4, 5));
        var back = new byte[16];
        bitmap.GetImageData(3, 4, 2, 2, back);
        Assert.Equal([255, 0, 0, 255, 0, 0, 255, 128, 0, 0, 0, 0, 200, 100, 50, 255], back);
        var outside = new byte[4];
        bitmap.GetImageData(-5, -5, 1, 1, outside);
        Assert.Equal([0, 0, 0, 0], outside);
        _ = ctx;
    }

    [Fact]
    public void GradientsInterpolateTheirStops()
    {
        (CanvasBitmap bitmap, Canvas2D ctx) = Make(101, 1);
        CanvasGradient gradient = CanvasGradient.Linear(0.5f, 0, 100.5f, 0);
        gradient.AddColorStop(0, 0x000000FF);
        gradient.AddColorStop(1, 0xFFFFFFFF);
        ctx.FillStyle = gradient;
        ctx.FillRect(0, 0, 101, 1);
        Assert.Equal(0x000000FFu, Pixel(bitmap, 0, 0));
        Assert.InRange((int)(Pixel(bitmap, 50, 0) >> 24), 126, 129);
        Assert.Equal(0xFFFFFFFFu, Pixel(bitmap, 100, 0));
        Assert.False(gradient.AddColorStop(1.5f, 0));
        Assert.Null(CanvasGradient.Radial(0, 0, -1, 0, 0, 1));
    }

    [Fact]
    public void DrawImageScalesASourceRectangle()
    {
        (CanvasBitmap source, Canvas2D from) = Make(4, 4);
        from.FillStyle = new CanvasColor(0xFF0000FF);
        from.FillRect(0, 0, 2, 4);
        from.FillStyle = new CanvasColor(0x0000FFFF);
        from.FillRect(2, 0, 2, 4);
        (CanvasBitmap bitmap, Canvas2D ctx) = Make();
        ctx.ImageSmoothingEnabled = false;
        ctx.DrawImage(CanvasImageSource.From(source), 0, 0, 4, 4, 0, 0, 16, 16);
        Assert.Equal(0xFF0000FFu, Pixel(bitmap, 3, 3));
        Assert.Equal(0x0000FFFFu, Pixel(bitmap, 12, 3));
        Assert.Equal(0u, Pixel(bitmap, 17, 3));
        // A source rectangle of the blue half alone.
        ctx.DrawImage(CanvasImageSource.From(source), 2, 0, 2, 4, 0, 0, 4, 4);
        Assert.Equal(0x0000FFFFu, Pixel(bitmap, 0, 0));
    }

    [Fact]
    public void TextIsShapedMeasuredAndFilled()
    {
        (CanvasBitmap bitmap, Canvas2D ctx) = Make(120, 30);
        Assert.True(CanvasFont.TryParse("bold 20px sans-serif", out CanvasFont font));
        Assert.Equal("bold 20px sans-serif", font.Text);
        ctx.Font = font;
        CanvasTextMetrics metrics = ctx.MeasureText("Hello");
        Assert.InRange(metrics.Width, 40, 70);
        Assert.InRange(metrics.ActualAscent, 12, 20);
        ctx.FillText("Hello", 0, 22);
        int inked = 0;
        for (int x = 0; x < 120; x++)
        {
            for (int y = 0; y < 30; y++)
                inked += (Pixel(bitmap, x, y) & 0xFF) > 128 ? 1 : 0;
        }
        Assert.InRange(inked, 80, 600);
        Assert.Equal(0u, Pixel(bitmap, 100, 15));               // nothing past the measured width
        Assert.False(CanvasFont.TryParse("not a font", out _));
        Assert.True(CanvasFont.TryParse("12pt Arial", out font));
        Assert.Equal("16px Arial", font.Text);
    }

    [Fact]
    public void ColoursParseAndSerializeAsCanvasesDo()
    {
        Assert.True(CanvasNames.TryParseColor("red", out uint red));
        Assert.Equal("#ff0000", CanvasNames.Serialize(red));
        Assert.True(CanvasNames.TryParseColor("rgba(1, 2, 3, 0.5)", out uint half));
        Assert.Equal("rgba(1, 2, 3, 0.5)", CanvasNames.Serialize(half));
        Assert.True(CanvasNames.TryParseColor("transparent", out uint none));
        Assert.Equal("rgba(0, 0, 0, 0)", CanvasNames.Serialize(none));
        Assert.False(CanvasNames.TryParseColor("nonsense", out _));
        Assert.False(CanvasNames.TryParseColor("red; color: blue", out _));
        Assert.True(CanvasNames.TryParseColor("light-dark(#00ff00, #ff0000)", out uint light));     // WE26: chosen, not kept for an element
        Assert.Equal("#00ff00", CanvasNames.Serialize(light));
        Assert.True(CanvasNames.TryParse("destination-out", out CanvasComposite op));
        Assert.Equal(CanvasComposite.DestinationOut, op);
        Assert.False(CanvasNames.TryParse("Destination-Out", out _));
    }

    [Fact]
    public void APngRoundTripsThroughTheDecoder()
    {
        (CanvasBitmap bitmap, Canvas2D ctx) = Make(3, 2);
        ctx.FillStyle = new CanvasColor(0x336699FF);
        ctx.FillRect(0, 0, 2, 2);
        DecodedImage decoded = PngDecoder.Decode(bitmap.EncodePng());
        Assert.Equal((3, 2), (decoded.Width, decoded.Height));
        Assert.Equal([0x33, 0x66, 0x99, 0xFF], decoded.Rgba[..4]);
        Assert.Equal([0, 0, 0, 0], decoded.Rgba[8..12]);
        Assert.Null(new CanvasBitmap(0, 5).EncodePng());
    }

    /// <summary>
    /// A canvas element is a replaced box of its attributes' size, 300 × 150 without them; once a context drew, the layout
    /// resolves its image, and each drawing after it marks the element for paint and presents its frame at the update.
    /// </summary>
    [Fact]
    public void TheElementShowsItsBitmapAtTheNextUpdate()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = BlazorNative.Parsing.MarkupParser.Parse("<html><body style=\"margin:0\"><canvas id=\"a\" width=\"40\" height=\"20\"></canvas><canvas id=\"b\"></canvas></body></html>", "canvas.html", atoms, diagnostics)!;
        var sheets = new List<Css.CssStyleSheet> { Css.UserAgentStyleSheet.Parse(atoms, diagnostics) };
        var style = new Style.StyleEngine(atoms, sheets, 400, 300, diagnostics);
        var images = new ImageStore();
        var view = new DocumentView(document, style, new LayoutEngine(TextPorts.Vendored, diagnostics) { Images = images });
        Element a = Tree.ById(document, "a"), b = Tree.ById(document, "b");
        var bitmap = new CanvasBitmap(40, 20);
        bitmap.Attach(a);
        var ctx = new Canvas2D(bitmap);
        ctx.FillRect(0, 0, 10, 10);
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Equal((40 * 64, 20 * 64), (view.Layout.BoxOf(a).Width, view.Layout.BoxOf(a).Height));
        Assert.Equal((300 * 64, 150 * 64), (view.Layout.BoxOf(b).Width, view.Layout.BoxOf(b).Height));
        LayoutBox box = view.Layout.BoxFor(a);
        Assert.True(box.ImageId >= 0);
        Assert.Equal((40, 20), (images[box.ImageId].Width, images[box.ImageId].Height));
        Assert.Equal(1, images[box.ImageId].Live.Version);
        Assert.Equal(-1, view.Layout.BoxFor(b).ImageId);
        ctx.FillRect(10, 0, 10, 10);
        Assert.Equal(ViewChange.Repainted, view.Update(400, 300));
        Assert.Equal(2, images[box.ImageId].Live.Version);
        Assert.Equal(ViewChange.None, view.Update(400, 300));
        bitmap.Resize(80, 20);
        a.SetAttribute("width", "80");
        Assert.Equal(ViewChange.LaidOut, view.Update(400, 300));
        Assert.Equal(80 * 64, view.Layout.BoxOf(a).Width);
    }

    /// <summary>The reference pages' canvases, drawn by their scripts, render as Chromium's within the render tests' budgets.</summary>
    [Theory]
    [InlineData("73-canvas-paths")]
    [InlineData("74-canvas-paint")]
    [InlineData("75-canvas-text-images")]
    public void ReferencePagesDrawTheirCanvases(string page)
    {
        (Document document, LayoutEngine engine) = ReferencePages.Layout(page);
        foreach (Element canvas in Tree.Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Where(e => e.Tag == KnownAtoms.Canvas))
        {
            if (canvas.GetAttribute(KnownAtoms.Id) == "empty")
                Assert.Equal(-1, engine.BoxFor(canvas).ImageId);
            else
                Assert.True(engine.BoxFor(canvas).ImageId >= 0, $"{page}: #{canvas.GetAttribute(KnownAtoms.Id)} shows no bitmap");
        }
    }
}

/// <summary>
/// The reference pages' canvas scripts (<c>&lt;script type="text/canvas" data-for="ID"&gt;</c>, 73–75), run against the
/// engine's <see cref="Canvas2D"/>: the statements those pages write, as Chromium runs them on load: <c>const</c> bindings,
/// assignments to the context's attributes, calls on the context, gradients, patterns and paths, numbers with
/// <c>Math.PI</c> and the four operators, strings, arrays, and <c>document.getElementById</c> for an image or a canvas.
/// </summary>
internal sealed class CanvasScript
{
    private sealed class MathObject;

    private sealed class DocumentObject;

    private readonly BlazorNative.Dom.Document _document;
    private readonly string _location;
    private readonly Dictionary<Element, CanvasBitmap> _bitmaps = new Dictionary<Element, CanvasBitmap>();
    private readonly Dictionary<string, object> _variables = new Dictionary<string, object> { ["Math"] = new MathObject(), ["document"] = new DocumentObject() };

    private CanvasScript(BlazorNative.Dom.Document document, string location) => (_document, _location) = (document, location);

    /// <summary>Whether <paramref name="html"/> has canvas scripts to run.</summary>
    public static bool Has(string html) => html.Contains("type=\"text/canvas\"", StringComparison.Ordinal);

    /// <summary>Draws every canvas of <paramref name="document"/> that has a script, in document order, attached to its element.</summary>
    public static void Run(BlazorNative.Dom.Document document, string location)
    {
        var session = new CanvasScript(document, location);
        foreach ((string _, Element script) in Tree.Elements(document.DocumentElement!, "html:0").ToList())
        {
            if (script.Tag != KnownAtoms.Script || script.GetAttribute(KnownAtoms.Type) != "text/canvas")
                continue;
            Element canvas = Tree.ById(document, script.GetAttribute("data-for")!);
            var bitmap = new CanvasBitmap(BoxTreeBuilder.CanvasSide(canvas, KnownAtoms.Width, 300), BoxTreeBuilder.CanvasSide(canvas, KnownAtoms.Height, 150));
            bitmap.Attach(canvas);
            session._bitmaps[canvas] = bitmap;
            session._variables["ctx"] = new Canvas2D(bitmap) { Fonts = () => TextPorts.Vendored };
            string source = ((TextNode)script.FirstChild!).Data;
            foreach (string statement in source.Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                new Parser(statement, session).Statement();
        }
    }

    private sealed class Parser(string text, CanvasScript session)
    {
        private readonly Dictionary<string, object> variables = session._variables;
        private int _at;

        public void Statement()
        {
            if (Word("const") || Word("let"))
            {
                string name = Identifier();
                Expect('=');
                variables[name] = Expression();
                return;
            }
            int start = _at;
            string first = Identifier();
            if (Peek('.'))
            {
                _at++;
                string member = Identifier();
                if (Peek('='))
                {
                    _at++;
                    Set(variables[first], member, Expression());
                    return;
                }
            }
            _at = start;
            Expression();
        }

        private object Expression()
        {
            object value = Term();
            while (Skip() && _at < text.Length && text[_at] is '*' or '/' or '+' or '-')
            {
                char op = text[_at++];
                double right = Convert.ToDouble(Term(), CultureInfo.InvariantCulture), left = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                value = op switch { '*' => left * right, '/' => left / right, '+' => left + right, _ => left - right };
            }
            return value;
        }

        private object Term()
        {
            Skip();
            char c = text[_at];
            if (c == '-')
            {
                _at++;
                return -Convert.ToDouble(Term(), CultureInfo.InvariantCulture);
            }
            if (char.IsAsciiDigit(c) || c == '.')
            {
                int start = _at;
                while (_at < text.Length && (char.IsAsciiDigit(text[_at]) || text[_at] == '.'))
                    _at++;
                return double.Parse(text[start.._at], CultureInfo.InvariantCulture);
            }
            if (c is '"' or '\'')
            {
                int end = text.IndexOf(c, _at + 1);
                string s = text[(_at + 1)..end];
                _at = end + 1;
                return s;
            }
            if (c == '[')
            {
                _at++;
                var items = new List<object>();
                while (!Peek(']'))
                {
                    items.Add(Expression());
                    if (Peek(','))
                        _at++;
                }
                _at++;
                return items;
            }
            if (Word("true"))
                return true;
            if (Word("false"))
                return false;
            if (Word("new"))
            {
                string type = Identifier();
                Arguments();
                return type == "Path2D" ? new CanvasPath() : throw new NotSupportedException(type);
            }
            object value = variables[Identifier()];
            while (Peek('.'))
            {
                _at++;
                string member = Identifier();
                value = Peek('(') ? session.Call(value, member, Arguments()) : Get(value, member);
            }
            return value;
        }

        private List<object> Arguments()
        {
            Expect('(');
            var args = new List<object>();
            while (!Peek(')'))
            {
                args.Add(Expression());
                if (Peek(','))
                    _at++;
            }
            _at++;
            return args;
        }

        private bool Skip()
        {
            while (_at < text.Length && char.IsWhiteSpace(text[_at]))
                _at++;
            return true;
        }

        private bool Peek(char c) => Skip() && _at < text.Length && text[_at] == c;

        private void Expect(char c)
        {
            if (!Peek(c))
                throw new FormatException($"'{c}' expected at {_at} of '{text}'");
            _at++;
        }

        private bool Word(string word)
        {
            Skip();
            if (string.CompareOrdinal(text, _at, word, 0, word.Length) != 0 || _at + word.Length < text.Length && char.IsAsciiLetterOrDigit(text[_at + word.Length]))
                return false;
            _at += word.Length;
            return true;
        }

        private string Identifier()
        {
            Skip();
            int start = _at;
            while (_at < text.Length && (char.IsAsciiLetterOrDigit(text[_at]) || text[_at] == '_'))
                _at++;
            return text[start.._at];
        }
    }

    private static float F(object value) => (float)Convert.ToDouble(value, CultureInfo.InvariantCulture);

    private static object Get(object target, string member) => (target, member) switch
    {
        (MathObject, "PI") => System.Math.PI,
        (CanvasTextMetrics metrics, "width") => (double)metrics.Width,
        _ => throw new NotSupportedException($"{target.GetType().Name}.{member}"),
    };

    private static CanvasPaint Paint(object value, CanvasPaint current)
        => value is CanvasPaint paint ? paint : value is string text && CanvasNames.TryParseColor(text, out uint rgba) ? new CanvasColor(rgba) : current;

    private static void Set(object target, string member, object value)
    {
        var ctx = (Canvas2D)target;
        switch (member)
        {
            case "fillStyle": ctx.FillStyle = Paint(value, ctx.FillStyle); break;
            case "strokeStyle": ctx.StrokeStyle = Paint(value, ctx.StrokeStyle); break;
            case "lineWidth": ctx.LineWidth = F(value); break;
            case "miterLimit": ctx.MiterLimit = F(value); break;
            case "lineDashOffset": ctx.LineDashOffset = F(value); break;
            case "globalAlpha": ctx.GlobalAlpha = F(value); break;
            case "lineCap": ctx.LineCap = Enum.Parse<CanvasLineCap>((string)value, ignoreCase: true); break;
            case "lineJoin": ctx.LineJoin = Enum.Parse<CanvasLineJoin>((string)value, ignoreCase: true); break;
            case "textAlign": ctx.TextAlign = Enum.Parse<CanvasTextAlign>((string)value, ignoreCase: true); break;
            case "textBaseline": ctx.TextBaseline = Enum.Parse<CanvasTextBaseline>((string)value, ignoreCase: true); break;
            case "imageSmoothingEnabled": ctx.ImageSmoothingEnabled = (bool)value; break;
            case "font":
                if (CanvasFont.TryParse((string)value, out CanvasFont font))
                    ctx.Font = font;
                break;
            case "globalCompositeOperation":
                if (CanvasNames.TryParse((string)value, out CanvasComposite op))
                    ctx.GlobalCompositeOperation = op;
                break;
            default: throw new NotSupportedException("ctx." + member);
        }
    }

    private object Call(object target, string member, List<object> a)
    {
        float At(int i) => F(a[i]);
        switch (target)
        {
            case DocumentObject when member == "getElementById":
                return Tree.ById(_document, (string)a[0]);
            case CanvasGradient gradient when member == "addColorStop":
                CanvasNames.TryParseColor((string)a[1], out uint stop);
                gradient.AddColorStop(At(0), stop);
                return null;
            case CanvasPath path:
                return PathCall(path, member, a);
        }
        var ctx = (Canvas2D)target;
        switch (member)
        {
            case "save": ctx.Save(); return null;
            case "restore": ctx.Restore(); return null;
            case "translate": ctx.Translate(At(0), At(1)); return null;
            case "rotate": ctx.Rotate(At(0)); return null;
            case "scale": ctx.Scale(At(0), At(1)); return null;
            case "transform": ctx.TransformBy(At(0), At(1), At(2), At(3), At(4), At(5)); return null;
            case "setTransform": ctx.SetTransform(At(0), At(1), At(2), At(3), At(4), At(5)); return null;
            case "resetTransform": ctx.ResetTransform(); return null;
            case "beginPath": ctx.BeginPath(); return null;
            case "fill":
                ctx.Fill(a.Count > 0 && a[0] is CanvasPath p ? p : null, a.Count > 0 && a[^1] is "evenodd");
                return null;
            case "stroke": ctx.Stroke(a.Count > 0 ? (CanvasPath)a[0] : null); return null;
            case "clip":
                ctx.Clip(a.Count > 0 && a[0] is CanvasPath c ? c : null, a.Count > 0 && a[^1] is "evenodd");
                return null;
            case "fillRect": ctx.FillRect(At(0), At(1), At(2), At(3)); return null;
            case "strokeRect": ctx.StrokeRect(At(0), At(1), At(2), At(3)); return null;
            case "clearRect": ctx.ClearRect(At(0), At(1), At(2), At(3)); return null;
            case "setLineDash": ctx.SetLineDash(((List<object>)a[0]).Select(F).ToArray()); return null;
            case "fillText": ctx.FillText((string)a[0], At(1), At(2), a.Count > 3 ? At(3) : null); return null;
            case "strokeText": ctx.StrokeText((string)a[0], At(1), At(2), a.Count > 3 ? At(3) : null); return null;
            case "measureText": return ctx.MeasureText((string)a[0]);
            case "createLinearGradient": return CanvasGradient.Linear(At(0), At(1), At(2), At(3));
            case "createRadialGradient": return CanvasGradient.Radial(At(0), At(1), At(2), At(3), At(4), At(5));
            case "createConicGradient": return CanvasGradient.Conic(At(0), At(1), At(2));
            case "createPattern":
                return new CanvasPattern(Source((Element)a[0]), (string)a[1] switch
                {
                    "repeat-x" => CanvasRepetition.RepeatX, "repeat-y" => CanvasRepetition.RepeatY, "no-repeat" => CanvasRepetition.NoRepeat, _ => CanvasRepetition.Repeat,
                });
            case "drawImage":
            {
                CanvasImageSource image = Source((Element)a[0]);
                if (a.Count == 3)
                    ctx.DrawImage(image, 0, 0, image.Width, image.Height, At(1), At(2), image.Width, image.Height);
                else if (a.Count == 5)
                    ctx.DrawImage(image, 0, 0, image.Width, image.Height, At(1), At(2), At(3), At(4));
                else
                    ctx.DrawImage(image, At(1), At(2), At(3), At(4), At(5), At(6), At(7), At(8));
                return null;
            }
            case "getImageData":
            {
                int w = (int)At(2), h = (int)At(3);
                var data = new byte[w * h * 4];
                ctx.Bitmap.GetImageData((int)At(0), (int)At(1), w, h, data);
                return (data, w, h);
            }
            case "putImageData":
            {
                (byte[] data, int w, int h) = ((byte[], int, int))a[0];
                if (a.Count == 3)
                    ctx.Bitmap.PutImageData(data, w, h, (int)At(1), (int)At(2), 0, 0, w, h);
                else
                    ctx.Bitmap.PutImageData(data, w, h, (int)At(1), (int)At(2), (int)At(3), (int)At(4), (int)At(5), (int)At(6));
                return null;
            }
            default:
                return PathCall(ctx.Path, member, a);
        }
    }

    private static object PathCall(CanvasPath path, string member, List<object> a)
    {
        float At(int i) => F(a[i]);
        switch (member)
        {
            case "moveTo": path.MoveTo(At(0), At(1)); break;
            case "lineTo": path.LineTo(At(0), At(1)); break;
            case "closePath": path.ClosePath(); break;
            case "quadraticCurveTo": path.QuadraticCurveTo(At(0), At(1), At(2), At(3)); break;
            case "bezierCurveTo": path.BezierCurveTo(At(0), At(1), At(2), At(3), At(4), At(5)); break;
            case "arc": path.Arc(At(0), At(1), At(2), At(3), At(4), a.Count > 5 && (bool)a[5]); break;
            case "arcTo": path.ArcTo(At(0), At(1), At(2), At(3), At(4)); break;
            case "ellipse": path.Ellipse(At(0), At(1), At(2), At(3), At(4), At(5), At(6), a.Count > 7 && (bool)a[7]); break;
            case "rect": path.Rect(At(0), At(1), At(2), At(3)); break;
            case "roundRect":
            {
                // One or two radii, as the pages write them: all corners alike, or upper-left and lower-right, then the others.
                float[] radii = ((List<object>)a[4]).Select(F).ToArray();
                (float X, float Y)[] corners = radii.Length == 1
                    ? [(radii[0], radii[0]), (radii[0], radii[0]), (radii[0], radii[0]), (radii[0], radii[0])]
                    : [(radii[0], radii[0]), (radii[1], radii[1]), (radii[0], radii[0]), (radii[1], radii[1])];
                path.RoundRect(At(0), At(1), At(2), At(3), corners);
                break;
            }
            default: throw new NotSupportedException("path." + member);
        }
        return null;
    }

    /// <summary>A canvas's bitmap as it is now, or an image's decoded pixels, loaded beside the page.</summary>
    private CanvasImageSource Source(Element element)
        => element.Tag == KnownAtoms.Canvas
            ? CanvasImageSource.From(_bitmaps[element])
            : CanvasImageSource.From(ImageStore.Load(element.GetAttribute(KnownAtoms.Src)!, _location, new FileResources()));
}
