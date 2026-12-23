using System.Globalization;
using System.Text.Json;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Parsing;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>The style engine (UI-Engine-Plan.md §4.5) against Chromium's computed styles of the reference pages.</summary>
[Collection(TextPorts.Collection)]
public class StyleTests
{
    /// <summary>Properties whose CSSOM resolved value is the used value once laid out: compared only when ours is already absolute.</summary>
    private static readonly HashSet<string> LayoutResolved =
    [
        "width", "height", "top", "right", "bottom", "left", "margin-top", "margin-right", "margin-bottom", "margin-left",
        "padding-top", "padding-right", "padding-bottom", "padding-left",
        "transform-origin",
    ];

    /// <summary>
    /// Whether two serialised colours are the same sRGB colour within a step a channel: Chromium keeps a colour in the space
    /// it was written in (<c>oklch(…)</c>, <c>color(srgb …)</c> for a mix), the engine resolves it to sRGB (Web-Pages-Plan WE22).
    /// </summary>
    private static bool SameColor(string ours, string theirs)
    {
        if (Rgba(ours) is not { } a || Rgba(theirs) is not { } b)
            return false;
        for (int shift = 0; shift < 32; shift += 8)
        {
            if (Math.Abs((int)(a >> shift & 0xFF) - (int)(b >> shift & 0xFF)) > 1)
                return false;
        }
        return true;

        static uint? Rgba(string text)
        {
            bool linear = text.StartsWith("color(srgb-linear ", StringComparison.Ordinal);
            if ((linear || text.StartsWith("color(srgb ", StringComparison.Ordinal)) && text.EndsWith(')'))
            {
                string[] parts = text[(linear ? 18 : 11)..^1].Replace("/", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length is not (3 or 4))
                    return null;
                float[] v = parts.Select(p => float.Parse(p, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                for (int c = 0; linear && c < 3; c++)
                    v[c] = v[c] <= 0.0031308f ? v[c] * 12.92f : 1.055f * MathF.Pow(v[c], 1 / 2.4f) - 0.055f;
                return Byte(v[0]) << 24 | Byte(v[1]) << 16 | Byte(v[2]) << 8 | Byte(v.Length == 4 ? v[3] : 1);
            }
            if (!text.StartsWith("rgb", StringComparison.Ordinal) && !text.StartsWith("lab(", StringComparison.Ordinal) && !text.StartsWith("lch(", StringComparison.Ordinal)
                && !text.StartsWith("ok", StringComparison.Ordinal))
                return null;
            CssDeclaration[] parsed = CssStyleSheet.ParseStyleAttribute("color: " + text, "chromium", new AtomTable(), new Diagnostics());
            return parsed.Length == 1 && parsed[0].Value.Kind == CssValueKind.Color ? parsed[0].Value.Rgba : null;

            static uint Byte(float unit) => (uint)MathF.Round(Math.Clamp(unit, 0, 1) * 255);
        }
    }

    [Theory]
    [MemberData(nameof(ReferencePages.All), MemberType = typeof(ReferencePages))]
    public void ComputedStylesMatchChromiums(string page)
    {
        (Document document, _, AtomTable atoms, Diagnostics diagnostics) = ReferencePages.Style(page);
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
        using JsonDocument reference = JsonDocument.Parse(File.ReadAllText(Repository.ReferenceExpected(page + ".style.json")));
        var chromium = reference.RootElement.GetProperty("elements").EnumerateArray()
            .ToDictionary(e => e.GetProperty("path").GetString()!, e => e.GetProperty("style"));
        var mismatches = new List<string>();
        int compared = 0;
        foreach ((string path, Element element) in Tree.Elements(document.DocumentElement!, "html:0"))
        {
            JsonElement theirs = chromium[path];
            Element parent = element.Parent as Element;
            while (parent != null && parent.Style![CssProperty.Display].Keyword == CssKeywords.Contents)
                parent = parent.Parent as Element;          // the box parent
            bool flexItem = parent != null && parent.Style![CssProperty.Display].Keyword is CssKeywords.Flex or CssKeywords.InlineFlex or CssKeywords.Grid or CssKeywords.InlineGrid
                            && element.Style![CssProperty.Display].Keyword != CssKeywords.Contents;
            bool tablePart = element.Style![CssProperty.Display].Keyword is CssKeywords.Table or CssKeywords.InlineTable or CssKeywords.TableCell
                or CssKeywords.TableRow or CssKeywords.TableRowGroup or CssKeywords.TableHeaderGroup or CssKeywords.TableFooterGroup
                or CssKeywords.TableColumn or CssKeywords.TableColumnGroup;
            for (int i = 0; i < CssProperties.Count; i++)
            {
                var property = (CssProperty)i;
                string name = CssProperties.Name(property);
                string ours = ChromiumFormat.Serialize(property, element.Style![property], element.Style, flexItem, atoms);
                // A flex item's width and height are what flexing made of them, a table's and its parts' what table layout
                // made of them (U1.6 and HM6 check those against Chromium's geometry).
                if (ours == null || (LayoutResolved.Contains(name) && (!ours.EndsWith("px", StringComparison.Ordinal) || ((flexItem || tablePart) && name is "width" or "height"))))
                    continue;
                // A width or height resolves to the used value, in Chromium's layout units: truncated to 1/64 px.
                if (name is "width" or "height" && ours.EndsWith("px", StringComparison.Ordinal) && float.TryParse(ours[..^2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float px))
                    ours = ChromiumFormat.Px(MathF.Truncate(px * 64 + 0.01f) / 64);
                compared++;
                string expected = theirs.GetProperty(name).GetString()!;
                if (ours != expected && !(property == CssProperty.Transform && SameMatrix(ours, expected)) && !SameColor(ours, expected))
                    mismatches.Add($"{path} {name}: ours {ours}, Chromium {expected}");
            }
        }
        Assert.True(mismatches.Count == 0, $"{mismatches.Count} of {compared} differ:\n" + string.Join("\n", mismatches.Take(40)));
    }

    /// <summary>
    /// Two matrices equal to a unit in the sixth digit: the engine keeps an angle and the matrix in floats, Chromium in
    /// doubles, so an entry a float's step from a rounding boundary (cos(atan2(30, 120)) = 0.97014250…) prints a unit off.
    /// </summary>
    private static bool SameMatrix(string ours, string theirs)
    {
        static double[] Entries(string matrix) => matrix.StartsWith("matrix(", StringComparison.Ordinal)
            ? matrix["matrix(".Length..^1].Split(", ").Select(e => double.Parse(e, CultureInfo.InvariantCulture)).ToArray() : [];
        double[] a = Entries(ours), b = Entries(theirs);
        return a.Length == 6 && b.Length == 6 && a.Zip(b).All(p => Math.Abs(p.First - p.Second) <= 1.5 * Math.Pow(10, Math.Floor(Math.Log10(Math.Max(Math.Abs(p.Second), 1e-6))) - 5));
    }
}

/// <summary>Our computed values written as Chromium's getComputedStyle writes them; null where they cannot be compared.</summary>
internal static class ChromiumFormat
{
    public static string Serialize(CssProperty property, CssValue value, ComputedStyle style, bool flexItem, AtomTable atoms)
    {
        switch (property)
        {
            // CSSOM's resolved value of an automatic minimum size outside flex layout is 0.
            case CssProperty.MinWidth or CssProperty.MinHeight when value.IsKeyword(CssKeywords.Auto) && !flexItem:
                return "0px";
            // Chromium 158 writes the alignment properties' flex-start and flex-end this way.
            case CssProperty.AlignContent or CssProperty.AlignItems or CssProperty.AlignSelf or CssProperty.JustifyContent
                when value.IsKeyword(CssKeywords.FlexStart) || value.IsKeyword(CssKeywords.FlexEnd):
                return value.IsKeyword(CssKeywords.FlexStart) ? "flow-start" : "flow-end";
            case CssProperty.LineHeight when value.Kind == CssValueKind.Number:
                return Px(value.Number * style.FontSize);
            case CssProperty.FontWeight:
                return Number(value.Number);
            case CssProperty.Transform when value.Data is TransformList list:
            {
                // Chromium writes the functions composed, without the origin, as a matrix; percentages need the box (not compared).
                if (list.Functions.Any(f => f.Arguments.Any(a => a.Kind is CssValueKind.Percentage or CssValueKind.Sum)))
                    return null;
                Paint.Affine m = Paint.Affine.Of(list, [CssValue.Length(0, CssUnit.Px), CssValue.Length(0, CssUnit.Px)], 0, 0, 0, 0);
                return $"matrix({string.Join(", ", new[] { m.A, m.B, m.C, m.D, m.E, m.F }.Select(v => Number(MathF.Abs(v) < 1e-6f ? 0 : v)))})";
            }
            case CssProperty.ObjectPosition or CssProperty.TransformOrigin:
                return string.Join(" ", ((ValueList)value.Data!).Items.Select(i => Value(i, style, atoms)));
            case CssProperty.AspectRatio when value.Data is ValueList ratio:
                return (ratio.Items.Length == 3 ? "auto " : "") + $"{Number(ratio.Items[^2].Number)} / {Number(ratio.Items[^1].Number)}";
            case CssProperty.TransitionProperty:
                // Property ids as their names.
                return string.Join(", ", ((ValueList)value.Data!).Items.Select(i => i.Kind == CssValueKind.Number ? CssProperties.Name((CssProperty)(int)i.Number) : atoms.Name(i.Keyword)));
            // Background layer lists: one item per image, repeated or cut to their count (CSS Backgrounds 3 §3.1).
            case CssProperty.BackgroundImage or CssProperty.MaskImage:
                return string.Join(", ", Layers(value).Select(i => i.Kind == CssValueKind.Url ? Url((CssUrl)i.Data!) : Value(i, style, atoms)));
            case CssProperty.BackgroundPositionX or CssProperty.BackgroundPositionY or CssProperty.BackgroundAttachment or CssProperty.BackgroundOrigin
                or CssProperty.BackgroundClip:
                return string.Join(", ", PerLayer(value, style, 1).Select(i => Value(i[0], style, atoms)));
            // Chromium 158 gives no computed mask-position-x or -y.
            case CssProperty.MaskPositionX or CssProperty.MaskPositionY:
                return null;
            case CssProperty.BackgroundSize or CssProperty.MaskSize:
                return string.Join(", ", PerLayer(value, style, 2, property == CssProperty.MaskSize).Select(i =>
                    i[0].Keyword is CssKeywords.Cover or CssKeywords.Contain || (i[0].IsKeyword(CssKeywords.Auto) && i[1].IsKeyword(CssKeywords.Auto))
                        ? atoms.Name(i[0].Keyword) : $"{Value(i[0], style, atoms)} {Value(i[1], style, atoms)}"));
            case CssProperty.BackgroundRepeat or CssProperty.MaskRepeat:
                return string.Join(", ", PerLayer(value, style, 2, property == CssProperty.MaskRepeat).Select(i =>
                    i[0].Keyword == i[1].Keyword ? atoms.Name(i[0].Keyword)
                    : i[0].IsKeyword(CssKeywords.Repeat) && i[1].IsKeyword(CssKeywords.NoRepeat) ? "repeat-x"
                    : i[0].IsKeyword(CssKeywords.NoRepeat) && i[1].IsKeyword(CssKeywords.Repeat) ? "repeat-y"
                    : $"{atoms.Name(i[0].Keyword)} {atoms.Name(i[1].Keyword)}"));
            // Chromium writes a grid container's tracks as their used sizes, and its areas as strings: not compared.
            case CssProperty.GridTemplateColumns or CssProperty.GridTemplateRows or CssProperty.GridAutoColumns or CssProperty.GridAutoRows
                or CssProperty.GridTemplateAreas:
                return null;
            case CssProperty.GridRowStart or CssProperty.GridRowEnd or CssProperty.GridColumnStart or CssProperty.GridColumnEnd:
                return value.Data is ValueList span ? $"span {Number(span.Items[1].Number)}"
                    : value.Kind == CssValueKind.Number ? Number(value.Number) : atoms.Name(value.Keyword);
            case CssProperty.GridAutoFlow:
                return value.Data is ValueList flow ? (flow.Items[0].IsKeyword(CssKeywords.Row) ? "dense" : "column dense") : atoms.Name(value.Keyword);
            case CssProperty.TextDecorationLine:
                if (value.Kind == CssValueKind.Keyword)
                    return "none";
                int lines = (int)value.Number;
                return string.Join(" ", new[] { (CssValueParser.Underline, "underline"), (CssValueParser.Overline, "overline"), (CssValueParser.LineThrough, "line-through") }
                    .Where(l => (lines & l.Item1) != 0).Select(l => l.Item2));
            case CssProperty.ColorScheme:
                int schemes = (int)value.Number;
                return schemes == 0 ? "normal" : string.Join(" ", new[] { (CssValueParser.SchemeLight, "light"), (CssValueParser.SchemeDark, "dark"), (CssValueParser.SchemeOnly, "only") }
                    .Where(s => (schemes & s.Item1) != 0).Select(s => s.Item2));
        }
        return Value(value, style, atoms);
    }

    private static CssValue[] Layers(CssValue images) => images.Kind == CssValueKind.List ? ((ValueList)images.Data!).Items : [images];

    /// <summary>A layer list's items, <paramref name="stride"/> a layer, as given, up to as many layers as the style has background (or mask) images.</summary>
    private static IEnumerable<CssValue[]> PerLayer(CssValue list, ComputedStyle style, int stride, bool mask = false)
    {
        CssValue[] items = ((ValueList)list.Data!).Items;
        int layers = Layers(style[mask ? CssProperty.MaskImage : CssProperty.BackgroundImage]).Length, given = items.Length / stride;
        // Chromium 159 writes the list as given, not repeated to the images' count (as 158 did), cut where it is longer.
        return Enumerable.Range(0, Math.Min(layers, given)).Select(l => items.Skip(l * stride).Take(stride).ToArray());
    }

    /// <summary>A URL as written, quoted: the reference tool makes the pages' own files relative again, as the pages write them.</summary>
    private static string Url(CssUrl url) => $"url(\"{url.Url.Replace("\\", "\\\\").Replace("\"", "\\\"")}\")";

    /// <summary>getComputedStyle writes currentcolor as the colour it stands for.</summary>
    private static string Value(CssValue value, ComputedStyle style, AtomTable atoms) => value.Kind switch
    {
        CssValueKind.Keyword when value.Keyword == CssKeywords.Currentcolor => Color(style[CssProperty.Color].Rgba),
        CssValueKind.Keyword => atoms.Name(value.Keyword),
        CssValueKind.Length => Px(value.Number),
        CssValueKind.Percentage => Number(value.Number) + "%",
        CssValueKind.Sum => $"calc({Number(value.Percent)}% {(value.Number < 0 ? "-" : "+")} {Px(Math.Abs(value.Number))})",
        CssValueKind.Number => Number(value.Number),
        CssValueKind.Color => Color(value.Rgba),
        CssValueKind.FontFamilies => string.Join(", ", ((FontFamily[])value.Data!).Select(f => f.IsGeneric || !f.Name.Contains(' ') ? f.Name : "\"" + f.Name + "\"")),
        CssValueKind.LinearGradient => Gradient((LinearGradient)value.Data!, style, atoms),
        CssValueKind.Time => Number(value.Number) + "s",
        CssValueKind.Timing => value.Data is TimingFunction { Steps: true } steps
            ? $"steps({steps.Count}{(steps.Position == CssKeywords.End ? "" : ", " + atoms.Name(steps.Position))})"
            : value.Data is TimingFunction bezier ? $"cubic-bezier({Number(bezier.X1)}, {Number(bezier.Y1)}, {Number(bezier.X2)}, {Number(bezier.Y2)})" : null,
        CssValueKind.List => string.Join(", ", ((ValueList)value.Data!).Items.Select(i => Value(i, style, atoms))),
        CssValueKind.Shadow => string.Join(", ", ((ShadowList)value.Data!).Shadows.Select(s =>
            $"{Value(s.Color, style, atoms)} {Value(s.OffsetX, style, atoms)} {Value(s.OffsetY, style, atoms)} {Value(s.Blur, style, atoms)} {Value(s.Spread, style, atoms)}{(s.Inset ? " inset" : "")}")),
        _ => null,
    };

    private static string Gradient(LinearGradient gradient, ComputedStyle style, AtomTable atoms)
    {
        string direction = gradient.Corner switch
        {
            GradientCorner.TopLeft => "to left top",
            GradientCorner.TopRight => "to right top",
            GradientCorner.BottomLeft => "to left bottom",
            GradientCorner.BottomRight => "to right bottom",
            _ => gradient.AngleDegrees switch { 0 => "to top", 90 => "to right", 180 => null, 270 => "to left", var a => Number(a) + "deg" },
        };
        var parts = new List<string>();
        if (direction != null)
            parts.Add(direction);
        parts.AddRange(gradient.Stops.Select(s => Value(s.Color, style, atoms) + (s.Position.Kind == CssValueKind.None ? "" : " " + Value(s.Position, style, atoms))));
        return $"linear-gradient({string.Join(", ", parts)})";
    }

    public static string Px(float value) => Number(value) + "px";

    /// <summary>Six significant digits, as Chromium writes numbers.</summary>
    public static string Number(float value)
    {
        string text = ((double)value).ToString("G6", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;
    }

    private static string Color(uint rgba)
    {
        uint r = rgba >> 24, g = rgba >> 16 & 0xFF, b = rgba >> 8 & 0xFF, a = rgba & 0xFF;
        return a == 255 ? $"rgb({r}, {g}, {b})" : $"rgba({r}, {g}, {b}, {Number(Alpha(a))})";

        // The engine keeps 8 bits of alpha; Chromium writes the value as given: the shortest decimal that stands for the same byte.
        static float Alpha(uint a)
        {
            float twoPlaces = MathF.Round(a / 255f, 2);
            return (uint)MathF.Round(twoPlaces * 255) == a ? twoPlaces : MathF.Round(a / 255f, 3);
        }
    }
}

/// <summary>The cascade's own rules, and that the ancestor filter and the matched-properties cache change no result.</summary>
[Collection(TextPorts.Collection)]
public class CascadeTests
{
    private const string Page = """
        <html><head><style>
        :root { --accent: #2e6da4; --gap: 6px; --loop: var(--loop); }
        p { color: green; margin: 1em; }
        .a { color: red !important; }
        #x { color: blue; }
        .b { color: var(--accent); padding: var(--gap) var(--missing, 2px); border-top: 1px solid var(--accent); }
        .c { color: var(--undefined); width: var(--loop); }
        .d { font-size: 20px; }
        .d .e { font-size: 1.5em; width: 2em; line-height: 150%; }
        .d div { width: 2em; } /* changes nothing (.d .e wins): for the ancestor filter to reject on the other divs */
        .f { border-width: 2.7px; border-style: solid; font-weight: bolder; }
        .g { width: inherit; color: unset; display: initial; }
        .h { display: flex; } .h > span { display: inline; }
        </style></head><body>
        <p id="x" class="a">important wins over id</p>
        <p id="x2" style="color: purple">attribute over rules</p>
        <p class="a" style="color: orange !important">important attribute over important rule</p>
        <div class="b">variables</div>
        <div class="c">invalid at computed-value time</div>
        <div class="d"><div class="e">relative sizes</div></div>
        <div class="f">borders</div>
        <div style="width: 40px; color: #010203"><div class="g">keywords</div></div>
        <div class="h"><span>blockified</span></div>
        <p>the cache's</p><p>the cache's</p>
        </body></html>
        """;

    private static (Document Document, StyleEngine Engine, AtomTable Atoms) Styled(bool filter = true, bool cache = true)
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(Page, "page.html", atoms, diagnostics)!;
        string css = ((TextNode)document.DocumentElement!.FirstElementChild!.FirstElementChild!.FirstChild!).Data;
        var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics), CssStyleSheet.Parse(css, "page.html", CssOrigin.Author, atoms, diagnostics) };
        Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
        var engine = new StyleEngine(atoms, sheets, 800, 600, diagnostics) { UseAncestorFilter = filter, UseMatchedPropertiesCache = cache };
        engine.Style(document);
        return (document, engine, atoms);
    }

    private static Element[] BodyChildren(Document document)
    {
        var list = new List<Element>();
        for (Element e = document.DocumentElement!.FirstElementChild!.NextElementSibling!.FirstElementChild; e != null; e = e.NextElementSibling)
            list.Add(e);
        return list.ToArray();
    }

    private static string Color(Element element) => ChromiumFormat.Serialize(CssProperty.Color, element.Style![CssProperty.Color], element.Style, false, element.Document.Atoms);

    private static string Value(Element element, CssProperty property) => ChromiumFormat.Serialize(property, element.Style![property], element.Style, false, element.Document.Atoms);

    [Fact]
    public void TheCascadeOrdersOriginImportanceSpecificityAndAttributes()
    {
        Element[] e = BodyChildren(Styled().Document);
        Assert.Equal("rgb(255, 0, 0)", Color(e[0]));            // .a !important beats #x
        Assert.Equal("rgb(128, 0, 128)", Color(e[1]));          // the style attribute beats p
        Assert.Equal("rgb(255, 165, 0)", Color(e[2]));          // an important attribute beats an important rule
        Assert.Equal("16px", Value(e[0], CssProperty.MarginTop)); // 1em at 16px
    }

    [Fact]
    public void VariablesSubstituteWithFallbacksAndInvalidOnesAreUnset()
    {
        Element[] e = BodyChildren(Styled().Document);
        Assert.Equal("rgb(46, 109, 164)", Color(e[3]));
        Assert.Equal("6px", Value(e[3], CssProperty.PaddingTop));
        Assert.Equal("2px", Value(e[3], CssProperty.PaddingRight));      // the fallback of an undefined variable
        Assert.Equal("rgb(46, 109, 164)", Value(e[3], CssProperty.BorderTopColor));   // through a shorthand
        Assert.Equal("1px", Value(e[3], CssProperty.BorderTopWidth));
        Assert.Equal("rgb(0, 0, 0)", Color(e[4]));              // undefined, no fallback: color unset, so inherited
        Assert.Equal("auto", Value(e[4], CssProperty.Width));   // a cycle: invalid, width unset, so initial
    }

    [Fact]
    public void RelativeValuesAndKeywordsCompute()
    {
        Element[] e = BodyChildren(Styled().Document);
        Element inner = e[5].FirstElementChild!;
        Assert.Equal("30px", Value(inner, CssProperty.FontSize));        // 1.5em of 20px
        Assert.Equal("60px", Value(inner, CssProperty.Width));           // 2em of its own 30px
        Assert.Equal("45px", Value(inner, CssProperty.LineHeight));      // 150% of 30px
        Assert.Equal("2px", Value(e[6], CssProperty.BorderTopWidth));    // 2.7px floored
        Assert.Equal("700", Value(e[6], CssProperty.FontWeight));        // bolder than 400
        Assert.Equal("0px", Value(e[0], CssProperty.BorderTopWidth));    // style none: no width
        Element g = e[7].FirstElementChild!;
        Assert.Equal("40px", Value(g, CssProperty.Width));               // inherit on a non-inherited property
        Assert.Equal("rgb(1, 2, 3)", Color(g));                          // unset on an inherited one
        Assert.Equal("inline", Value(g, CssProperty.Display));           // initial
        Assert.Equal("block", Value(e[8].FirstElementChild!, CssProperty.Display));   // a flex item is blockified
    }

    /// <summary>
    /// What a restyle allocates does not depend on how many entries the document's other elements put in the
    /// matched-properties cache before it (Tech-Debt S104: its dictionary grew in whichever restyle first passed its size).
    /// </summary>
    [Fact]
    public void ARestylesBytesDoNotDependOnWhatOtherElementsCached()
    {
        var bytes = new List<long>();
        for (int others = 0; others <= 120; others += 4)
        {
            var markup = new System.Text.StringBuilder("<!DOCTYPE html><html><head><style>#panel.on { color: #ff0000 }");
            for (int i = 0; i < 20; i++)
                markup.Append($" .c{i} {{ width: {i}px }}");
            for (int i = 0; i < others; i++)
                markup.Append($" .o{i} {{ height: {i}px }}");
            markup.Append("</style></head><body><div id=\"panel\">");
            for (int i = 0; i < 20; i++)
                markup.Append($"<div class=\"c{i}\"></div>");
            markup.Append("</div>");
            for (int i = 0; i < others; i++)
                markup.Append($"<div class=\"o{i}\"></div>");
            markup.Append("</body></html>");
            var diagnostics = new Diagnostics();
            Document document = MarkupParser.Parse(markup.ToString(), "page.html", new AtomTable(), diagnostics)!;
            string css = ((TextNode)document.DocumentElement!.FirstElementChild!.FirstElementChild!.FirstChild!).Data;
            var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(document.Atoms, diagnostics), CssStyleSheet.Parse(css, "page.html", CssOrigin.Author, document.Atoms, diagnostics) };
            var engine = new StyleEngine(document.Atoms, sheets, 800, 600, diagnostics);
            engine.Style(document);
            Tree.ById(document, "panel").SetAttribute(document.Atoms.Intern("class"), "on");     // 20 new keys under its new colour
            long before = GC.GetAllocatedBytesForCurrentThread();
            engine.Style(document);
            bytes.Add(GC.GetAllocatedBytesForCurrentThread() - before);
        }
        bytes.RemoveAt(0);                                              // the first pays for what runs first
        Assert.True(bytes.Max() - bytes.Min() < 512, string.Join(", ", bytes));
    }

    [Fact]
    public void TheFilterAndTheCacheChangeNothing()
    {
        (Document reference, _, AtomTable atoms) = Styled(filter: false, cache: false);
        foreach ((bool filter, bool cache) in new[] { (true, false), (false, true), (true, true) })
        {
            (Document document, StyleEngine engine, _) = Styled(filter, cache);
            Assert.Equal(filter, engine.SelectorsRejectedByFilter > 0);     // .d div, for every div outside .d
            Assert.Equal(cache, engine.CacheHits > 0);
            var expected = Tree.Elements(reference.DocumentElement!, "html:0").ToArray();
            var actual = Tree.Elements(document.DocumentElement!, "html:0").ToArray();
            Assert.Equal(expected.Length, actual.Length);
            for (int i = 0; i < expected.Length; i++)
            {
                for (int p = 0; p < CssProperties.Count; p++)
                    Assert.Equal(expected[i].Element.Style![(CssProperty)p], actual[i].Element.Style![(CssProperty)p]);
            }
        }
    }

    /// <summary>
    /// On each reference page, alike with and without the filter and the cache. Whether they took part is
    /// <see cref="TheFilterAndTheCacheChangeNothing"/>'s to show: most pages have no selector the filter rejects, and
    /// some no element the cache serves.
    /// </summary>
    [Theory]
    [MemberData(nameof(ReferencePages.All), MemberType = typeof(ReferencePages))]
    public void TheFilterAndTheCacheChangeNothingOnTheReferencePages(string page)
    {
        var reference = ReferencePages.Style(page, filter: false, cache: false).Document;
        Document document = ReferencePages.Style(page).Document;
        var expected = Tree.Elements(reference.DocumentElement!, "html:0").ToArray();
        var actual = Tree.Elements(document.DocumentElement!, "html:0").ToArray();
        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++)
        {
            for (int p = 0; p < CssProperties.Count; p++)
                Assert.Equal(expected[i].Element.Style![(CssProperty)p], actual[i].Element.Style![(CssProperty)p]);
        }
    }

    /// <summary>P2's bound on what restyling allocates per element restyled (Performance-Plan.md §9; ~850 B before P2).</summary>
    private const double RestyleBytesPerElement = 450;

    /// <summary>P3's bound on a paint-only change on body, which restyles body alone (Performance-Plan.md §9; 2.42 MB before P2).</summary>
    private const long PaintOnlyChangeBytes = 16 * 1024;

    /// <summary>
    /// A paint-only change on body, warm: what each costs and how many elements it restyles. The animator is attached, as
    /// in a view. Each change gives body's style attribute another text, found among those parsed before (Performance-Plan.md
    /// P21). With narrowing off
    /// (<see cref="StyleEngine.UseNarrowInvalidation"/>) the change restyles every element, as before P3: P2's measure.
    /// </summary>
    private static (long BytesPerChange, int RestyledPerChange) RestyleCost(Document document, StyleEngine engine, bool narrow)
    {
        _ = new Animation.Animations(engine);
        engine.UseNarrowInvalidation = narrow;
        engine.Style(document);
        Element body = document.DocumentElement!.FirstElementChild!.NextElementSibling!;
        int style = document.Atoms.Intern("style");
        string[] variants = ["outline-color: #102030", "outline-color: #203040"];
        for (int i = 0; i < 4; i++)
        {
            body.SetAttribute(style, variants[i % 2]);
            engine.Style(document);
        }
        const int Changes = 10;
        int styled = engine.ElementsStyled;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Changes; i++)
        {
            body.SetAttribute(style, variants[i % 2]);
            engine.Style(document);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        return (allocated / Changes, (engine.ElementsStyled - styled) / Changes);
    }

    [Theory]
    [MemberData(nameof(ReferencePages.All), MemberType = typeof(ReferencePages))]
    public void ARestyleAllocatesWithinItsBoundPerElementOnTheReferencePages(string page)
    {
        (Document document, StyleEngine engine, _, _) = ReferencePages.Style(page);
        (long bytes, int restyled) = RestyleCost(document, engine, narrow: false);
        // Bootstrap's *,::after,::before rule cascades every restyled element's pseudo-elements again (Tech-Debt S100): three
        // styles an element, each with a slot per computed-style group (18 since SVG-Plan SV6's svg group).
        double bound = page == "48-bootstrap-tables" ? 725 : RestyleBytesPerElement;
        Assert.True((double)bytes / restyled <= bound, $"{(double)bytes / restyled:F0} B per element over {restyled} elements restyled");
    }

    [Theory]
    [MemberData(nameof(ReferencePages.All), MemberType = typeof(ReferencePages))]
    public void APaintOnlyChangeOnBodyRestylesBodyAloneOnTheReferencePages(string page)
    {
        (Document document, StyleEngine engine, _, _) = ReferencePages.Style(page);
        (long bytes, int restyled) = RestyleCost(document, engine, narrow: true);
        // With :has() the change may reach what body's ancestors and earlier siblings match: html and head restyle too (WE17).
        Assert.Equal(document.HasSelectors ? 3 : 1, restyled);
        Assert.True(bytes <= PaintOnlyChangeBytes, $"{bytes} B per change");
    }

    /// <summary>
    /// The bounds on a page shaped like the spike's (Performance-Plan.md §1): sections of lists and cards, nearly every
    /// element with classes of its own, var() under overridden custom properties, list markers and ::before.
    /// </summary>
    [Fact]
    public void ARestyleAllocatesWithinItsBoundsOnASpikeLikePage()
    {
        var css = new System.Text.StringBuilder(":root { --accent: #2e6da4; } body { color: var(--accent); background-color: #cc22a8; }\n");
        var html = new System.Text.StringBuilder();
        const int Classes = 96;
        for (int i = 0; i < Classes; i++)
        {
            css.Append($".c{i} {{ padding: {i % 7}px {i % 5}px; color: var(--accent); }}\n");
            css.Append($".card.c{i} {{ --accent: #{i * 9 % 256:x2}40{i * 5 % 256:x2}; width: {40 + i}px; font-weight: bold; }}\n");
            css.Append($"li.c{i} > span {{ line-height: 1.4; margin: 0 {i % 3}em; }}\n");
            css.Append($".c{i}.card::before {{ content: \"{i}\"; }}\n");
        }
        html.Append("<!DOCTYPE html><html><head><style>").Append(css).Append("</style></head><body>");
        for (int s = 0; s < 8; s++)
        {
            html.Append($"<section class=\"c{s}\"><header class=\"card c{s + 1}\">head</header><ul>");
            for (int l = 0; l < 12; l++)
            {
                int c = (s * 12 + l) * 7 % Classes;
                html.Append($"<li class=\"c{c}\"><span class=\"c{(c + 5) % Classes}\">item</span><div class=\"card c{(c + 11) % Classes}\"><p>text</p></div></li>");
            }
            html.Append("</ul></section>");
        }
        html.Append("</body></html>");
        foreach (bool narrow in new[] { false, true })
        {
            var atoms = new AtomTable();
            var diagnostics = new Diagnostics();
            Document document = MarkupParser.Parse(html.ToString(), "spike-like.html", atoms, diagnostics)!;
            var sheets = new List<CssStyleSheet> { UserAgentStyleSheet.Parse(atoms, diagnostics), CssStyleSheet.Parse(css.ToString(), "spike-like.html", CssOrigin.Author, atoms, diagnostics) };
            Assert.True(diagnostics.Count == 0, diagnostics.Count > 0 ? diagnostics[0].ToString() : null);
            var engine = new StyleEngine(atoms, sheets, 1280, 800, diagnostics);
            (long bytes, int restyled) = RestyleCost(document, engine, narrow);
            if (narrow)
            {
                Assert.Equal(1, restyled);
                Assert.True(bytes <= PaintOnlyChangeBytes, $"{bytes} B per change");
            }
            else
            {
                Assert.True(restyled > 400, $"{restyled} elements restyled");
                Assert.True((double)bytes / restyled <= RestyleBytesPerElement, $"{(double)bytes / restyled:F0} B per element over {restyled} elements restyled");
            }
        }
    }

    [Fact]
    public void GroupsAreSharedAndRestylingFollowsTheDirtyFlags()
    {
        (Document document, StyleEngine engine, AtomTable atoms) = Styled();
        Element[] e = BodyChildren(document);
        Element body = (Element)e[0].Parent!;
        Assert.Same(body.Style!.Group(CssGroup.Font), e[3].Style!.Group(CssGroup.Font));     // nothing changed the font: the parent's group
        Assert.Same(e[0].Style!.Group(CssGroup.Flex), e[3].Style!.Group(CssGroup.Flex));     // both initial

        int styled = engine.ElementsStyled;
        engine.Style(document);
        Assert.Equal(styled, engine.ElementsStyled);                                         // nothing dirty: nothing styled

        e[5].SetAttribute(atoms.Intern("data-untested"), "1");
        engine.Style(document);
        Assert.Equal(styled, engine.ElementsStyled);                                         // no selector tests the attribute

        e[6].SetAttribute(KnownAtoms.Class, "f b");
        engine.Style(document);
        Assert.Equal(styled += 1, engine.ElementsStyled);                                    // .b, tested on its subject only: the element alone, though its colour changed, as it has no children

        e[5].SetAttribute(KnownAtoms.Class, "d b");
        engine.Style(document);
        Assert.Equal(styled + 2, engine.ElementsStyled);                                     // the element, and its one child for the colour it inherits
        Assert.Equal("rgb(46, 109, 164)", ChromiumFormat.Serialize(CssProperty.Color, e[5].Style![CssProperty.Color], e[5].Style, false, atoms));
        Assert.Equal(NodeFlags.None, e[5].Flags & (NodeFlags.StyleDirty | NodeFlags.ChildStyleDirty));
        Assert.True(e[5].Flags.HasFlag(NodeFlags.LayoutDirty));                              // restyled: layout must follow
    }

    /// <summary>
    /// A <c>dialog</c> shows only while it has <c>open</c>, as Chromium's sheet says (Tech-Debt E15): the Blazor Web App
    /// template's reconnect dialog stays hidden.
    /// </summary>
    [Fact]
    public void ADialogIsHiddenUntilOpen()
    {
        var atoms = new AtomTable();
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse("<!DOCTYPE html><html><head></head><body><dialog>closed</dialog><dialog open>open</dialog></body></html>", "dialog.html", atoms, diagnostics)!;
        var engine = new StyleEngine(atoms, [UserAgentStyleSheet.Parse(atoms, diagnostics)], 800, 600, diagnostics);
        engine.Style(document);
        Element[] e = BodyChildren(document);
        Assert.Equal("none", Value(e[0], CssProperty.Display));
        Assert.Equal("block", Value(e[1], CssProperty.Display));
        int open = atoms.Intern("open");
        e[0].SetAttribute(open, "");
        e[1].RemoveAttribute(open);
        engine.Style(document);
        Assert.Equal("block", Value(e[0], CssProperty.Display));
        Assert.Equal("none", Value(e[1], CssProperty.Display));
    }
}
