using BlazorNative.Dom;
using BlazorNative.Layout;

namespace BlazorNative.Tests;

/// <summary>
/// <c>white-space</c> per inline run (Tech-Debt E25): where soft wrap opportunities fall between runs of different values,
/// and what that does to min-content and max-content widths, against Chromium 158 (read from probe pages with
/// <c>width: min-content</c> and <c>max-content</c>, 16 px Liberation Mono, whose advance is 9.6015625 px).
/// </summary>
[Collection(TextPorts.Collection)]
public class InlineWhiteSpaceTests
{
    private const float Advance = 9.6015625f;
    private const string N = "white-space: nowrap", W = "white-space: normal", P = "white-space: pre", PW = "white-space: pre-wrap";

    /// <summary>
    /// "xxxx", a space and "yyyy" with an inline element's edge between them; Chromium's min-content and max-content
    /// widths in characters. Four is a break between the words, nine or ten none.
    /// </summary>
    public static TheoryData<string, string, int, int> Boundaries => new()
    {
        // nowrap spans in a block that wraps: the space decides, a collapsed one too.
        { "", $"xxxx<span style=\"{N}\"> yyyy</span>", 9, 9 },
        { "", $"xxxx <span style=\"{N}\">yyyy</span>", 4, 9 },
        { "", $"<span style=\"{N}\">xxxx</span> yyyy", 4, 9 },
        { "", $"<span style=\"{N}\">xxxx </span>yyyy", 9, 9 },
        { "", $"xxxx<span style=\"{N}\"> </span>yyyy", 9, 9 },
        { "", $"xxxx<span style=\"{N}\"></span> yyyy", 4, 9 },
        { "", $"xxxx <span style=\"{N}\"> yyyy</span>", 4, 9 },
        { "", $"<span style=\"{N}\">xxxx </span> yyyy", 4, 9 },
        // normal spans in a nowrap block: a wrapping element closing before a space breaks before it.
        { N, $"xxxx<span style=\"{W}\"> yyyy</span>", 4, 9 },
        { N, $"xxxx <span style=\"{W}\">yyyy</span>", 9, 9 },
        { N, $"<span style=\"{W}\">xxxx</span> yyyy", 4, 9 },
        { N, $"<span style=\"{W}\">xxxx </span>yyyy", 4, 9 },
        { N, $"xxxx<span style=\"{W}\"> </span>yyyy", 4, 9 },
        { N, $"xxxx<span style=\"{W}\"></span> yyyy", 4, 9 },
        { N, $"xxxx <span style=\"{W}\"></span>yyyy", 9, 9 },
        { N, $"xxxx <span style=\"{W}\"> yyyy</span>", 4, 9 },
        { N, $"<span style=\"{W}\">xxxx </span> yyyy", 4, 9 },
        { N, $"<span style=\"{W}\">xxxx</span><b style=\"{N}\"> yyyy</b>", 9, 9 },
        // pre: its spaces are kept and do not hang.
        { "", $"xxxx<span style=\"{P}\"> yyyy</span>", 9, 9 },
        { "", $"xxxx <span style=\"{P}\">yyyy</span>", 4, 9 },
        { "", $"<span style=\"{P}\">xxxx</span> yyyy", 4, 9 },
        { "", $"<span style=\"{P}\">xxxx </span>yyyy", 9, 9 },
        { "", $"<span style=\"{P}\">xxxx </span> yyyy", 5, 10 },
        { P, $"xxxx<span style=\"{W}\"> yyyy</span>", 4, 9 },
        { P, $"xxxx <span style=\"{W}\">yyyy</span>", 9, 9 },
        { P, $"<span style=\"{W}\">xxxx</span> yyyy", 5, 9 },
        { P, $"<span style=\"{W}\">xxxx </span>yyyy", 4, 9 },
        { P, $"xxxx<span style=\"{W}\"></span> yyyy", 5, 9 },
        { P, $"xxxx <span style=\"{W}\"></span>yyyy", 9, 9 },
        { P, $"xxxx <span style=\"{W}\"> yyyy</span>", 5, 10 },
        { P, $"<span style=\"{W}\">xxxx </span> yyyy", 5, 10 },
        // pre-wrap: kept spaces that wrap after them and hang.
        { N, $"xxxx<span style=\"{PW}\"> yyyy</span>", 4, 9 },
        { N, $"xxxx <span style=\"{PW}\">yyyy</span>", 9, 9 },
        { N, $"<span style=\"{PW}\">xxxx</span> yyyy", 4, 9 },
        { N, $"<span style=\"{PW}\">xxxx </span>yyyy", 4, 9 },
        { N, $"xxxx <span style=\"{PW}\"> yyyy</span>", 5, 10 },
        { N, $"<span style=\"{PW}\">xxxx </span> yyyy", 4, 10 },
        { PW, $"xxxx<span style=\"{N}\"> yyyy</span>", 9, 9 },
        { PW, $"xxxx <span style=\"{N}\">yyyy</span>", 4, 9 },
        { PW, $"<span style=\"{N}\">xxxx</span> yyyy", 4, 9 },
        { PW, $"<span style=\"{N}\">xxxx </span>yyyy", 9, 9 },
        { PW, $"<span style=\"{N}\">xxxx </span> yyyy", 5, 10 },
        { PW, "xxxx yyyy", 4, 9 },
        // Boundaries without a space: an element that does not wrap closing into a parent that does.
        { "", $"<span style=\"{N}\">xxxx-</span>yyyy", 5, 9 },
        { N, $"xxxx-<span style=\"{W}\">yyyy</span>", 9, 9 },
        { N, $"<span style=\"{W}\">xxxx-</span>yyyy", 5, 9 },
        { "", $"xxxx-<span style=\"{N}\">yyyy</span>", 5, 9 },
        { N, $"<span style=\"{W}\">xxxx</span>-yyyy", 9, 9 },
        { N, $"<span style=\"{W}\">xxxx-</span><b>yyyy</b>", 5, 9 },
        { "", $"<span style=\"{N}\"><b style=\"{W}\">xxxx </b>yyyy</span>", 4, 9 },
        { "", $"<span style=\"{N}\">xxxx<b style=\"{W}\"> yyyy</b></span>", 4, 9 },
        { N, "<span style=\"white-space: pre-line\">xxxx yyyy</span>", 4, 9 },
    };

    [Theory]
    [MemberData(nameof(Boundaries))]
    public void SoftWrapOpportunitiesBetweenRunsAreChromiums(string block, string content, int minCharacters, int maxCharacters)
    {
        (float min, float max) = Widths(block, content);
        Assert.Equal(minCharacters * Advance, min, 0.02f);
        Assert.Equal(maxCharacters * Advance, max, 0.02f);
    }

    /// <summary>Atomic inlines (40 px inline-blocks) break by their parent's white-space; Chromium's widths in px.</summary>
    [Theory]
    [InlineData("", $"<span style=\"{N}\"><i></i></span><i></i>", 40, 80)]
    [InlineData(N, $"<span style=\"{W}\"><i></i></span><i></i>", 40, 80)]
    [InlineData("", $"<i></i><span style=\"{N}\"><i></i></span>", 40, 80)]
    [InlineData(N, $"<i></i><span style=\"{W}\"><i></i></span>", 80, 80)]
    [InlineData(N, $"xxxx<span style=\"{W}\"><i></i></span>", 4 * Advance + 40, 4 * Advance + 40)]
    [InlineData("", $"<span style=\"{N}\">xxxx</span><i></i>", 40, 4 * Advance + 40)]
    [InlineData("", $"<span style=\"{N}\"><i></i></span>xxxx", 40, 4 * Advance + 40)]
    [InlineData("", $"aa <span style=\"{N}\"><i></i><i></i><i></i></span> bb", 120, 120 + 6 * Advance)]
    public void AtomicInlinesBreakByTheirParentsWhiteSpace(string block, string content, float minPx, float maxPx)
    {
        (float min, float max) = Widths(block, content);
        Assert.Equal(minPx, min, 0.02f);
        Assert.Equal(maxPx, max, 0.02f);
    }

    /// <summary>
    /// A nowrap block's min-content takes an inline-block at its own min-content (Chromium: 76.83 px, eight characters);
    /// the engine took every line whole at max-content until E25.
    /// </summary>
    [Fact]
    public void ANowrapBlockMeasuresItsInlineBlocksAtMinContent()
    {
        (float min, float max) = Widths(N, $"aa <b style=\"display: inline-block; {W}\">bb cc dd</b> ee");
        Assert.Equal(8 * Advance, min, 0.02f);
        Assert.Equal(14 * Advance, max, 0.02f);
    }

    /// <summary>
    /// Lines at 58 px (six characters): a nowrap span keeps its words on one line and overflows, the text around it
    /// wraps; a normal span in a nowrap block wraps inside only. Chromium's lines, read from its characters' rects.
    /// </summary>
    [Theory]
    [InlineData("", $"aa <span style=\"{N}\">bb cc dd</span> ee", "aa|bb cc dd|ee")]
    [InlineData("", $"aa <span style=\"{N}\">bb cc </span>dd ee", "aa|bb cc dd|ee")]
    [InlineData("", $"aa<span style=\"{N}\"> bb cc</span> dd", "aa bb cc|dd")]
    [InlineData("", $"aa <span style=\"{N}\"> bb cc </span> dd ee", "aa|bb cc|dd ee")]
    [InlineData(N, $"aa bb <span style=\"{W}\">cc dd ee</span> ff gg", "aa bb cc|dd ee|ff gg")]
    [InlineData(N, $"aa bb <span style=\"{W}\">cc dd </span>ff gg", "aa bb cc|dd|ff gg")]
    [InlineData(N, $"aa bb<span style=\"{W}\"> cc dd</span> ff gg", "aa bb|cc dd|ff gg")]
    [InlineData("", $"aa <span style=\"{P}\">bb  cc dd</span> ee", "aa|bb  cc dd|ee")]
    [InlineData("", $"aa <span style=\"{N}\">bb <span style=\"{W}\">cc dd</span> ee</span> ff", "aa|bb cc|dd ee|ff")]
    public void LinesBreakAsChromiumsDo(string block, string content, string lines)
    {
        (Document document, DocumentView view) = MarkupPage.Load($$"""
            <!DOCTYPE html><html><head><style>body { margin: 0; font: 16px monospace; }</style></head>
            <body><div id="t" style="width: 58px; {{block}}">{{content}}</div></body></html>
            """);
        var byLine = new SortedDictionary<int, string>();
        Collect(view.Layout.BoxFor(Tree.ById(document, "t")));
        Assert.Equal(lines, string.Join("|", byLine.Values.Select(l => l.Trim())));

        void Collect(LayoutBox box)
        {
            foreach (TextFragment fragment in box.Fragments)
            {
                string text = box.Text.Data[fragment.Start..fragment.End].Replace('\n', ' ');
                byLine[fragment.Rect.Y] = byLine.GetValueOrDefault(fragment.Rect.Y, "") + text;
            }
            foreach (LayoutBox child in box.Children)
                Collect(child);
        }
    }

    /// <summary>The content's min-content and max-content widths in px, as inline-blocks shrink to fit 1 px and 400 px.</summary>
    private static (float Min, float Max) Widths(string block, string content)
    {
        (Document document, DocumentView view) = MarkupPage.Load($$"""
            <!DOCTYPE html><html><head><style>body { margin: 0; font: 16px monospace; } .t { display: inline-block; }
            i { display: inline-block; width: 40px; height: 8px; }</style></head>
            <body><div style="width: 1px"><div class="t" id="min" style="{{block}}">{{content}}</div></div>
            <div><div class="t" id="max" style="{{block}}">{{content}}</div></div></body></html>
            """);
        return (view.Layout.BoxOf(Tree.ById(document, "min")).Width / 64f, view.Layout.BoxOf(Tree.ById(document, "max")).Width / 64f);
    }
}
