using BlazorNative.Dom;
using BlazorNative.Css;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Text;

namespace BlazorNative.Tests;

/// <summary>
/// <c>@font-face</c> (CSS Fonts 4 §4) and font fallback (Tech-Debt E6, Hosting-Model-Plan HM7): the rule's descriptors, its
/// sources tried in order, faces kept to their document, characters a font lacks drawn from the family list's other
/// faces, the vendored faces and the system's.
/// </summary>
[Collection(TextPorts.Collection)]
public class FontFaceTests
{
    private readonly AtomTable _atoms = new();

    private const char Check = '✓';        // in Noto Sans Symbols 2, not in Liberation

    private CssStyleSheet Sheet(string css, Diagnostics diagnostics, string location = null)
        => CssStyleSheet.Parse(css, "page.css", CssOrigin.Author, _atoms, diagnostics, location ?? Repository.ReferencePages("page.css"));

    private static Font Load(string path) => Font.Load(File.ReadAllBytes(path), out _)!;

    [Fact]
    public void DescriptorsAreReadAndTheRestReported()
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = Sheet("""
            @font-face { font-family: My Icons; src: url(a.woff2) format("woff2"), url("b.ttf") format(truetype), local("Some Face"), url(c.ttf) tech(variations), bad; font-weight: 300 700; font-style: oblique 10deg; font-display: swap; unicode-range: U+0-FF, u+4??, U+1F600; size-adjust: 90%; }
            @font-face { font-family: "Only Family"; }
            @font-face { font-family: serif; src: url(x.ttf); }
            @media (min-width: 1px) { @font-face { font-family: Inner; src: url(x.ttf); } }
            p { color: red }
            """, diagnostics);
        CssFontFace face = Assert.Single(sheet.FontFaces);
        Assert.Equal("My Icons", face.Family);
        Assert.Equal([new CssFontSource("a.woff2", "woff2", null), new CssFontSource("b.ttf", "truetype", null), new CssFontSource(null, null, "Some Face")], face.Sources);
        Assert.Equal((300, 700, true, FontDisplay.Swap), (face.MinWeight, face.MaxWeight, face.Italic, face.Display));
        Assert.Equal([(0, 0xFF), (0x400, 0x4FF), (0x1F600, 0x1F600)], face.UnicodeRange);
        Assert.Single(sheet.Rules);
        Assert.Equal(
            ["page.css:1:265: warning: @font-face descriptor 'size-adjust' is not supported; ignored",
             "page.css:2:1: warning: @font-face without a usable src; ignored",
             "page.css:3:14: warning: invalid @font-face 'font-family'; ignored",
             "page.css:3:1: warning: @font-face without a font-family; ignored",
             "page.css:4:27: warning: @font-face is not supported; ignored"],
            Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i].ToString()));
    }

    [Fact]
    public void SourcesAreTriedInOrderAndWhatFailsIsReported()
    {
        var diagnostics = new Diagnostics();
        CssStyleSheet sheet = Sheet("""
            @font-face { font-family: Icons; src: url(fa-solid-900.woff2) format("woff2"), url(no-such-font.ttf), url(disc.png), url(fa-solid-900.ttf); font-weight: 900; }
            @font-face { font-family: Nothing; src: url(no-such-font.ttf); }
            @font-face { font-family: Local Bold; src: local(LiberationSans-Bold); }
            """, diagnostics);
        var scope = Assert.IsType<FontScope>(FontScope.Load((TextPort)TextPorts.Vendored, [sheet], null, new FileResources(), diagnostics));
        Assert.Empty(scope.Faces);                                          // read once text needs them
        Assert.Equal(0, diagnostics.Count);
        foreach (string family in new[] { "Icons", "Nothing", "Local Bold" })
            scope.MatchFont([new FontFamily(family)], 400, false);
        Assert.Equal(["Icons 900", "Local Bold 400"], scope.Faces.Select(f => f.ToString()));
        Assert.Equal("Font Awesome 6 Free", scope.Faces[0].Font.FamilyName);
        Assert.Equal("Liberation Sans", scope.Faces[1].Font.FamilyName);
        string[] messages = [.. Enumerable.Range(0, diagnostics.Count).Select(i => diagnostics[i].Message)];
        Assert.Equal(4, messages.Length);
        Assert.StartsWith("@font-face 'Icons': no-such-font.ttf: ", messages[0]);          // the woff2 source is not read at all
        Assert.StartsWith("@font-face 'Icons': disc.png: not a font with TrueType outlines", messages[1]);
        Assert.StartsWith("@font-face 'Nothing': no-such-font.ttf: ", messages[2]);
        Assert.Equal("@font-face 'Nothing': no source loaded; the family is not defined", messages[3]);
    }

    [Fact]
    public void ADocumentsFacesServeThatDocumentAlone()
    {
        var port = (TextPort)TextPorts.Vendored;
        var diagnostics = new Diagnostics();
        ITextPort scope = FontScope.Load(port, [Sheet("@font-face { font-family: Icons; src: url(fa-solid-900.ttf); }", diagnostics)], null, new FileResources(), diagnostics);
        Assert.Equal(0, diagnostics.Count);
        FontFamily[] families = [new FontFamily("Icons"), new FontFamily("Liberation Mono")];
        Assert.Equal("Font Awesome 6 Free 900", scope.FontName(scope.MatchFont(families, 400, false)));
        Assert.Equal("Liberation Mono 400", port.FontName(port.MatchFont(families, 400, false)));
        Assert.Same(port, FontScope.Load(port, [Sheet("p { color: red }", diagnostics)], null, new FileResources(), diagnostics));

        // The icon font has no space: it comes from the next family, and the icons from the font.
        int font = scope.MatchFont(families, 400, false);
        var glyphs = new List<TextGlyph>();
        scope.Shape(font, 16, " ", glyphs);
        Assert.Equal(["419", "3/LiberationMono", "407"], glyphs.Select(g => scope.GlyphName(font, g.Glyph)));
        Assert.Equal(16 * 1229 / 2048f, glyphs[1].Advance);
    }

    /// <summary>A framed document (Mirror-Plan N1) loads its own faces, and does not see its parent's.</summary>
    [Fact]
    public void AFramedDocumentHasItsOwnFaces()
    {
        var diagnostics = new Diagnostics();
        const string Markup = "<!DOCTYPE html><html><head><style>@font-face { font-family: Icons; src: url(fa-solid-900.ttf); } p { font-family: Icons; }</style></head><body><p>x</p></body></html>";
        DocumentView view = DocumentLoader.Load(Repository.ReferencePages("framed.html"), Markup, TextPorts.Vendored, new FileResources(), diagnostics)!;
        view.Update(300, 150);
        Assert.Equal(0, diagnostics.Count);
        var scope = Assert.IsType<FontScope>(view.Layout.Text);
        Assert.Equal("Icons 400", Assert.Single(scope.Faces).ToString());
        Assert.Same(TextPorts.Vendored, scope.ForDocument([Sheet("p { color: red }", diagnostics)], null, new FileResources(), diagnostics));
    }

    /// <summary>A face a sheet adds after the first layout serves its family from the next update (Tech-Debt S99).</summary>
    [Fact]
    public void AFaceASheetAddsLaterServesItsFamily()
    {
        var diagnostics = new Diagnostics();
        const string Markup = "<!DOCTYPE html><html><head></head><body><span id=\"s\" style=\"font-family: Icons, Liberation Mono; font-weight: 900\">\uf015\uf007\uf015</span></body></html>";
        DocumentView view = DocumentLoader.Load(Repository.ReferencePages("late.html"), Markup, TextPorts.Vendored, new FileResources(), diagnostics)!;
        view.Update(640, 400);
        Assert.Same(TextPorts.Vendored, view.Layout.Text);
        Element span = Tree.ById(view.Document, "s");
        float before = view.Layout.BoxOf(span).Width;

        Element style = view.Document.CreateElement("style");
        style.AppendChild(view.Document.CreateText("@font-face { font-family: Icons; src: url(fa-solid-900.ttf); font-weight: 900; }"));
        view.Document.DocumentElement!.FirstElementChild!.AppendChild(style);
        view.Update(640, 400);
        var scope = Assert.IsType<FontScope>(view.Layout.Text);
        Assert.Equal("Icons 900", Assert.Single(scope.Faces).ToString());
        Assert.Equal("Font Awesome 6 Free 900", scope.FontName(scope.MatchFont([new FontFamily("Icons")], 900, false)));
        Assert.NotEqual(before, view.Layout.BoxOf(span).Width);              // the icons drawn from the face, not the fallback's boxes

        LayoutRect laid = view.Layout.BoxOf(span);
        view.Update(640, 400);
        Assert.Same(scope, view.Layout.Text);                                // nothing changed: the port is kept
        Assert.Equal(laid, view.Layout.BoxOf(span));
    }

    [Fact]
    public void ACharacterTheFontLacksComesFromAVendoredFaceThatHasIt()
    {
        var port = (TextPort)TextPorts.Vendored;
        int font = port.MatchFont([new FontFamily("Liberation Sans")], 400, false);
        var glyphs = new List<TextGlyph>(16);
        port.Shape(font, 20, $"a{Check}\U0001F842͸\n", glyphs);
        Assert.Equal(["68", "359/NotoSansSymbols2-Regular", "1210/NotoSansSymbols2-Regular", "0", "0"], glyphs.Select(g => port.GlyphName(font, g.Glyph)));
        Assert.Equal([0, 1, 2, 4, 5], glyphs.Select(g => g.Cluster));
        Font symbols = port.Face(font, glyphs[1].Glyph, out int plain);
        Assert.Equal(("Noto Sans Symbols 2", 359), (symbols.FamilyName, plain));
        Assert.Equal(20f * symbols.Advance(359) / symbols.UnitsPerEm, glyphs[1].Advance);

        // Warm, the run is the port's cached one: shaping it again allocates nothing.
        string text = $"a{Check}";
        port.Shape(font, 20, text, glyphs);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            port.Shape(font, 20, text, glyphs);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>fontconfig's configuration read in managed code: its dirs and includes, the files probed only once a character is missed.</summary>
    [Fact]
    public void TheSystemsFontsAreTheLastFallback()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("bn-fontconfig-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "conf.d"));
            Directory.CreateDirectory(Path.Combine(root.FullName, "fonts", "symbols"));
            File.Copy(Repository.Fonts("NotoSansSymbols2-Regular.ttf"), Path.Combine(root.FullName, "fonts", "symbols", "Symbols.ttf"));
            File.WriteAllText(Path.Combine(root.FullName, "fonts", "not-a-font.ttf"), "nothing");
            File.WriteAllText(Path.Combine(root.FullName, "fonts.conf"), """
                <?xml version="1.0"?>
                <!DOCTYPE fontconfig SYSTEM "urn:fontconfig:fonts.dtd">
                <fontconfig>
                  <dir>/nowhere/fonts</dir>
                  <include ignore_missing="yes">conf.d</include>
                  <match target="pattern"><edit name="hinting" mode="assign"><bool>false</bool></edit></match>
                </fontconfig>
                """);
            File.WriteAllText(Path.Combine(root.FullName, "conf.d", "10-local.conf"), "<fontconfig><dir>../fonts</dir></fontconfig>");
            File.WriteAllText(Path.Combine(root.FullName, "conf.d", "README"), "<fontconfig><dir>/not/read</dir></fontconfig>");

            SystemFonts system = SystemFonts.FromFontConfig(Path.Combine(root.FullName, "fonts.conf"));
            Assert.Equal(["/nowhere/fonts", Path.Combine(root.FullName, "fonts")], system.Directories);

            var set = new FontSet();
            set.Add(Load(Repository.Fonts("LiberationSans-Regular.ttf")));
            var port = new TextPort(set) { SystemFallback = system };
            int font = port.MatchFont([new FontFamily("sans-serif")], 400, false);
            var glyphs = new List<TextGlyph>();
            port.Shape(font, 16, "abc", glyphs);
            Assert.Equal(0, system.Probed);
            port.Shape(font, 16, $"a{Check}", glyphs);
            Assert.Equal(1, system.Probed);
            Assert.Equal("359/NotoSansSymbols2-Regular", port.GlyphName(font, glyphs[1].Glyph));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void AFaceRangeServesTheWeightsInsideIt()
    {
        Font font = Load(Repository.Fonts("LiberationSans-Regular.ttf"));
        var set = new FontSet();
        set.Add(new FontFace(font, "Range", 300, false, 600));
        var fonts = new List<Font>();
        Assert.True(set.AddBest("Range", 500, false, fonts));
        Assert.False(set.AddBest("Other", 500, false, fonts));
        Assert.Equal("Range 300-600", set.Faces[0].ToString());
    }
}
