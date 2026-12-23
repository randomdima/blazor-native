using System.Text;
using BlazorNative.Dom;
using BlazorNative.Html;

namespace BlazorNative.Tests;

/// <summary>
/// The HTML parser's API (Web-Pages-Plan.md WE2–WE4): what the conformance tier (html5lib-tests, the Html5Lib target)
/// does not see: input in pieces with the tree usable between them, the encoding sniffed from bytes, script points and
/// <c>document.write</c>, and what a shown document needs marked.
/// </summary>
[Collection(TextPorts.Collection)]
public class HtmlParserTests
{
    private static Element Body(Document document) => document.DocumentElement!.FirstElementChild!.NextElementSibling!;

    private static string Text(Element element) => element.TextContent;

    private static List<string> Tags(ParentNode parent)
    {
        var tags = new List<string>();
        for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
            tags.Add(child.Document.Atoms.Name(child.Tag));
        return tags;
    }

    [Fact]
    public void MalformedMarkupIsRecoveredAsBrowsersDo()
    {
        Document document = HtmlParser.Parse("<title>t</title><p class=x>one<p>two<b>bold<i>both</b>italic</i><table><td>cell</table>");
        Element body = Body(document);
        Assert.Equal(["p", "p"], Tags(body));
        Assert.Equal(DocumentMode.Quirks, document.Mode);                       // no doctype: so the table does not close the p
        Assert.Null(document.Doctype);
        Element second = body.FirstElementChild!.NextElementSibling!;
        Assert.Equal(["b", "i", "table"], Tags(second));                       // the adoption agency split the misnested i
        Assert.Equal("twoboldbothitaliccell", Text(second));
    }

    [Fact]
    public void TheDoctypeSetsTheModeAndForeignContentItsNamespaces()
    {
        Document document = HtmlParser.Parse("<!DOCTYPE html><svg viewbox='0 0 1 1'><foreignobject><p>x</p></foreignobject></svg><math><mi>y</mi></math><template><td>t</td></template>");
        Assert.Equal(DocumentMode.NoQuirks, document.Mode);
        Assert.Equal("html", document.Doctype!.Name);
        Element svg = Body(document).FirstElementChild!;
        Assert.Equal(ElementNamespace.Svg, svg.Namespace);
        Assert.Equal("viewBox", document.Atoms.Name(svg.AttributeName(0)));
        Element foreign = svg.FirstElementChild!;
        Assert.Equal("foreignObject", document.Atoms.Name(foreign.Tag));
        Assert.Equal(ElementNamespace.Html, foreign.FirstElementChild!.Namespace);
        Assert.Equal(ElementNamespace.MathML, svg.NextElementSibling!.FirstElementChild!.Namespace);
        Element template = Body(document).LastElementChild()!;
        Assert.Equal(KnownAtoms.Template, template.Tag);
        Assert.Null(template.FirstChild);
        Assert.Equal(["td"], Tags(template.TemplateContent!));
        Assert.Equal(DocumentMode.LimitedQuirks, HtmlParser.Parse("<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.0 Transitional//EN\" \"x\">").Mode);
    }

    [Fact]
    public void ATemplatesContentsBelongToAnInertDocument()
    {
        Document document = HtmlParser.Parse("<!DOCTYPE html><template id=a><x-item><b>t</b><!--c--><template id=b><i>n</i></template></x-item></template>");
        Element template = document.GetElementById("a")!;
        DocumentFragment content = template.TemplateContent!;
        Document inert = document.TemplateContentsOwner;
        Assert.Same(content, template.TemplateContent);
        Assert.Same(template, content.TemplateHost);
        Assert.Same(inert, content.Document);
        Assert.True(inert.IsTemplateContentsOwner);
        Assert.False(document.IsTemplateContentsOwner);
        Assert.Same(inert, inert.TemplateContentsOwner);                        // HTML §4.12.3: its own owner of contents
        Assert.Same(document.Atoms, inert.Atoms);
        var item = (Element)content.FirstChild!;
        Assert.Same(inert, item.Document);                                     // made in the intended parent's document
        Assert.Same(inert, item.FirstChild!.Document);
        Assert.Same(inert, ((Element)item.FirstChild!).FirstChild!.Document);
        Assert.Same(inert, item.FirstChild!.NextSibling!.Document);
        var nested = (Element)item.LastChild!;
        Assert.Same(inert, nested.TemplateContent!.Document);
        Assert.Equal(["i"], Tags(nested.TemplateContent));
        Assert.Same(content, document.TemplateContent(template));
        Assert.Null(Body(document).TemplateContent);
    }

    [Fact]
    public void AdoptingATemplateTakesItsContentsToTheNewDocumentsOwner()
    {
        Document from = HtmlParser.Parse("<template><p>x</p></template>");
        Element template = from.DocumentElement!.FirstElementChild!.FirstElementChild!;
        Document to = HtmlParser.Parse("<p>y</p>");
        Body(to).AppendChild(template);
        Assert.Same(to, template.Document);
        Assert.Same(to.TemplateContentsOwner, template.TemplateContent!.Document);
        Assert.Same(to.TemplateContentsOwner, template.TemplateContent!.FirstChild!.Document);

        // Contents cloned into the document are its own; moved in, they are adopted.
        Element p = (Element)template.TemplateContent!.FirstChild!;
        Body(to).AppendChild(template.TemplateContent!);
        Assert.Same(to, p.Document);
        Assert.Null(template.TemplateContent!.FirstChild);
    }

    [Fact]
    public void ATemplateCannotBeInsertedIntoItsOwnContents()
    {
        Document document = HtmlParser.Parse("<div><template></template></div>");
        Element div = Body(document).FirstElementChild!;
        Element template = div.FirstElementChild!;
        Assert.Throws<ArgumentException>(() => template.TemplateContent!.AppendChild(div));
        Assert.Throws<ArgumentException>(() => template.TemplateContent!.AppendChild(template));
    }

    [Fact]
    public void ATemplateSerialisesItsContents()
    {
        Document document = HtmlParser.Parse("<template><p class=a>x</p><!--c--></template>");
        Element template = document.DocumentElement!.FirstElementChild!.FirstElementChild!;
        Assert.Equal("<template><p class=\"a\">x</p><!--c--></template>", HtmlSerializer.Serialize(template));
    }

    [Fact]
    public void InputInPiecesIsParsedAsItArrives()
    {
        var parser = new HtmlDocumentParser();
        parser.Append("<!DOCTYPE html><html><body><p>Hel");
        Assert.Equal(HtmlParseStatus.NeedsInput, parser.Run());
        Element p = Body(parser.Document).FirstElementChild!;
        Assert.Equal("Hel", Text(p));                                           // text shows before its element ends
        parser.Append("lo</p><di");
        Assert.Equal(HtmlParseStatus.NeedsInput, parser.Run());
        Assert.Equal("Hello", Text(p));
        Assert.Single(Tags(Body(parser.Document)));                             // a tag is not made from half its text
        parser.Append("v>end");
        parser.Close();
        Assert.Equal(HtmlParseStatus.Done, parser.Run());
        Assert.Equal(["p", "div"], Tags(Body(parser.Document)));
        Assert.True(parser.IsDone);
    }

    /// <summary>Memory-Plan ME4: the parser kept its whole input and its largest token in its buffers for the document's life.</summary>
    [Fact]
    public void AParsedDocumentsBuffersAreLetGo()
    {
        string script = "<script>" + new string('s', 300_000) + "</script>";
        string markup = "<!DOCTYPE html><body>" + script + string.Concat(Enumerable.Repeat("<p class=a>some text &amp; more</p>", 20_000));
        var parser = new HtmlDocumentParser();
        parser.Append(Encoding.UTF8.GetBytes(markup));
        Assert.True(parser.HeldCapacity > markup.Length, $"{parser.HeldCapacity}");
        parser.Close();
        Assert.Equal(HtmlParseStatus.Done, parser.Run());
        Assert.True(parser.HeldCapacity < 1024, $"{parser.HeldCapacity} characters held after the parse");
        Assert.Equal(20_001, Tags(Body(parser.Document)).Count);
        Assert.False(parser.Write("late"));
    }

    /// <summary>
    /// Memory-Plan ME4: input that arrives in pieces is dropped once read, the buffer bounded by the pieces, not the
    /// document; scripts that write at their insertion point between drops give the tree a whole parse gives.
    /// </summary>
    [Fact]
    public void ConsumedInputIsDroppedAndWritesStillInsertAtTheirPoint()
    {
        var markup = new StringBuilder("<!DOCTYPE html><body>");
        for (int i = 0; i < 2_000; i++)
            markup.Append("<p id=p").Append(i).Append(">paragraph ").Append(i).Append(" with some text</p>").Append(i % 100 == 0 ? $"<script>w{i}</script>" : "");
        string text = markup.ToString();

        Document whole = Parse(text, piece: text.Length, paused: false, out _);
        foreach (bool paused in new[] { false, true })
        {
            Document pieces = Parse(text, piece: 4096, paused, out long held);
            Assert.Equal(HtmlSerializer.Serialize(whole.DocumentElement!), HtmlSerializer.Serialize(pieces.DocumentElement!));
            Assert.NotNull(pieces.GetElementById("written1900"));
            Assert.True(held < 64 * 1024, $"{held} characters held at most while parsing {text.Length}");
        }

        // paused: each script waits for the caller (an external script's way), which writes between BeginScript and EndScript.
        static Document Parse(string text, int piece, bool paused, out long held)
        {
            var parser = new HtmlDocumentParser { Scripting = true };
            if (!paused)
                parser.ScriptReached = script => parser.Write(Written(script));
            held = 0;
            for (int at = 0; at < text.Length; at += piece)
            {
                parser.Append(text.AsSpan(at, Math.Min(piece, text.Length - at)));
                RunToInput(parser);
                held = Math.Max(held, parser.HeldCapacity);
            }
            parser.Close();
            Assert.Equal(HtmlParseStatus.Done, RunToInput(parser));
            return parser.Document;
        }

        static HtmlParseStatus RunToInput(HtmlDocumentParser parser)
        {
            HtmlParseStatus status;
            while ((status = parser.Run()) == HtmlParseStatus.Script)
            {
                Element script = parser.BeginScript();
                Assert.True(parser.Write(Written(script)));
                parser.EndScript();
            }
            return status;
        }

        static string Written(Element script)
        {
            string name = ((TextNode)script.FirstChild!).Data;
            return $"<span id=written{name[1..]}>{name}</span>";
        }
    }

    [Fact]
    public void WhatArrivesAfterAStylePassIsMarkedForIt()
    {
        var parser = new HtmlDocumentParser();
        parser.Append("<body><div id=a><p>x</p>");
        parser.Run();
        Document document = parser.Document;
        document.ClearFlags(NodeFlags.AnyDirty);                               // as a style, layout and paint pass leave it
        parser.Append("<p>y</p></div>");
        parser.Run();
        Element div = Body(document).FirstElementChild!;
        Element added = div.LastElementChild()!;
        Assert.True((added.Flags & NodeFlags.StyleDirty) != 0);
        Assert.True((div.Flags & NodeFlags.LayoutDirty) != 0);
        Assert.True((document.Flags & NodeFlags.ChildStyleDirty) != 0, "the path from the root is marked");
    }

    [Fact]
    public void TheEncodingIsSniffedFromTheBytes()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding windows1251 = Encoding.GetEncoding(1251);

        Document meta = HtmlParser.Parse(Bytes(windows1251, "<meta charset=windows-1251><p>Привет</p>"));
        Assert.Equal("Привет", Text(Body(meta).FirstElementChild!));

        Document transport = HtmlParser.Parse(Bytes(windows1251, "<p>Привет</p>"), transportCharset: "cp1251");
        Assert.Equal("Привет", Text(Body(transport).FirstElementChild!));

        byte[] bom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("<meta charset=windows-1251><p>é</p>")];
        Assert.Equal("é", Text(Body(HtmlParser.Parse(bom)).FirstElementChild!));

        var parser = new HtmlDocumentParser();
        parser.Append(Encoding.Latin1.GetBytes("<p>é</p>"));
        parser.Close();
        parser.Run();
        Assert.Equal("windows-1252", parser.EncodingName);
        Assert.False(parser.EncodingCertain);
    }

    [Fact]
    public void AMetaPastThePrescanChangesTheEncodingOnTheFly()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding latin2 = Encoding.GetEncoding("iso-8859-2");
        string markup = "<!--" + new string('x', 1100) + "--><meta charset=iso-8859-2><p>Łódź</p>";
        var parser = new HtmlDocumentParser();
        byte[] bytes = Bytes(latin2, markup);
        for (int at = 0; at < bytes.Length; at += 100)
        {
            parser.Append(bytes.AsSpan(at, Math.Min(100, bytes.Length - at)));
            parser.Run();
        }
        parser.Close();
        Assert.Equal(HtmlParseStatus.Done, parser.Run());
        Assert.Equal("iso-8859-2", parser.EncodingName);
        Assert.True(parser.EncodingCertain);
        Assert.Equal("Łódź", Text(Body(parser.Document).FirstElementChild!));
    }

    [Fact]
    public void TheParserPausesAtEachScriptAndWritesInsertWhereItStopped()
    {
        var parser = new HtmlDocumentParser { Scripting = true };
        parser.Append("<p>before</p><script>one()</script><p>after</p><script>two()</script>");
        parser.Close();
        Assert.Equal(HtmlParseStatus.Script, parser.Run());
        Element script = parser.PendingScript!;
        Assert.Equal("one()", Text(script));
        Assert.Equal(["p", "script"], Tags(Body(parser.Document)));            // nothing after the script yet
        Assert.False(parser.Write("never"), "no insertion point outside a script");
        Assert.Equal(HtmlParseStatus.Script, parser.Resume(() => Assert.True(parser.Write("<span>written</span>"))));
        Assert.Equal("two()", Text(parser.PendingScript!));
        Assert.Equal(["p", "script", "span", "p", "script"], Tags(Body(parser.Document)));
        Assert.Equal(HtmlParseStatus.Done, parser.Resume());
    }

    [Fact]
    public async Task AScriptRunAsynchronouslyWritesAtItsInsertionPoint()
    {
        var parser = new HtmlDocumentParser { Scripting = true };
        parser.Append("<body><script>s</script><p>after</p>");
        parser.Close();
        Assert.Equal(HtmlParseStatus.Script, parser.Run());
        Element script = parser.BeginScript();
        await Task.Yield();
        Assert.True(parser.Write("<div id=w>"));
        Assert.NotNull(parser.Document.GetElementById("w"));                   // parsed there and then, as a browser's write is
        parser.EndScript();
        Assert.False(parser.Write("late"));
        Assert.Equal(HtmlParseStatus.Done, parser.Run());
        Assert.Equal("s", Text(script));
        Assert.Equal(["script", "div"], Tags(Body(parser.Document)));
        Assert.Equal(["p"], Tags(Body(parser.Document).LastElementChild()!));  // the unclosed div holds what follows
    }

    [Fact]
    public void ScriptsRunWhereTheParserReachesThemWrittenOnesNested()
    {
        var order = new List<string>();
        var parser = new HtmlDocumentParser { Scripting = true };
        parser.ScriptReached = script =>
        {
            string code = Text(script);
            order.Add(code);
            if (code == "outer")
            {
                parser.Write("<script>inner</script>");
                order.Add("outer after write");
            }
            return code != "blocking";
        };
        parser.Append("<body><script>outer</script><i>x</i><script>blocking</script><b>y</b>");
        parser.Close();
        Assert.Equal(HtmlParseStatus.Script, parser.Run());
        Assert.Equal(["outer", "inner", "outer after write", "blocking"], order);
        Assert.Equal("blocking", Text(parser.PendingScript!));
        Assert.Equal(HtmlParseStatus.Done, parser.Resume());
        Assert.Equal(["script", "script", "i", "script", "b"], Tags(Body(parser.Document)));
    }

    [Fact]
    public void WithoutScriptingNoscriptIsMarkupAndScriptsDoNotPause()
    {
        Document document = HtmlParser.Parse("<body><noscript><p>shown</p></noscript><script>x</script>");
        Element noscript = Body(document).FirstElementChild!;
        Assert.Equal(["p"], Tags(noscript));
        Document scripting = HtmlParser.Parse("<body><noscript><p>hidden</p></noscript>", scripting: true);
        Assert.Empty(Tags(Body(scripting).FirstElementChild!));
    }

    /// <summary>Web-Pages-Plan WE6: with scripting on, the user agent sheet hides <c>noscript</c> (HTML §15.3.1), over an author's rule too.</summary>
    [Fact]
    public void WithScriptingTheUserAgentSheetHidesNoscript()
    {
        Assert.True(TopOfP(scripting: false) > TopOfP(scripting: true));
        Assert.Equal(8 * 64, TopOfP(scripting: true));

        static int TopOfP(bool scripting)
        {
            Document document = HtmlParser.Parse("<body><noscript>a line of text</noscript><p id=p>after</p>", scripting: scripting);
            Assert.Equal(scripting, document.Scripting);
            var diagnostics = new Diagnostics();
            var sheets = new List<Css.CssStyleSheet>
            {
                Css.UserAgentStyleSheet.Parse(document.Atoms, diagnostics, document.Scripting),
                Css.CssStyleSheet.Parse("noscript { display: block; } p { margin: 0; }", "test.html", Css.CssOrigin.Author, document.Atoms, diagnostics),
            };
            var view = new DocumentView(document, new Style.StyleEngine(document.Atoms, sheets, 400, 300, diagnostics), new Layout.LayoutEngine(TextPorts.Vendored, diagnostics));
            view.Update(400, 300);
            return view.Layout.BoxOf(Tree.ById(document, "p")).Y;
        }
    }

    [Fact]
    public void AFragmentIsParsedInItsContext()
    {
        Document document = HtmlParser.Parse("<table><tbody></tbody></table>");
        Element tbody = Body(document).FirstElementChild!.FirstElementChild!;
        Element fragment = HtmlParser.ParseFragment("<tr><td>1<td>2", tbody);
        Assert.Equal(["tr"], Tags(fragment));
        Assert.Equal(["td", "td"], Tags(fragment.FirstElementChild!));
        Assert.Same(document, fragment.Document);
        Assert.Null(fragment.Parent);
    }

    private static byte[] Bytes(Encoding encoding, string text) => encoding.GetBytes(text);
}

internal static class ElementExtensions
{
    public static Element LastElementChild(this Element element)
    {
        Element last = null;
        for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
            last = child;
        return last;
    }
}
