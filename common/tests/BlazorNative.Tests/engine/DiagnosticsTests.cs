namespace BlazorNative.Tests;

public class DiagnosticsTests
{
    [Fact]
    public void DiagnosticsKeepTheirOrderAndNameTheirLocation()
    {
        var diagnostics = new Diagnostics();
        diagnostics.Warn(new SourceLocation("panel.css", 3, 5), "'box-shadow' is outside the supported subset");
        diagnostics.Error(new SourceLocation("panel.html", 12, 1), "</div> closes <span>");
        Assert.Equal(2, diagnostics.Count);
        Assert.Equal(1, diagnostics.Errors);
        Assert.Equal("panel.css:3:5: warning: 'box-shadow' is outside the supported subset", diagnostics[0].ToString());
        Assert.Equal("panel.html:12:1: error: </div> closes <span>", diagnostics[1].ToString());
    }
}

/// <summary>Diagnostics are bounded (Memory-Plan.md ME3): one entry per message and source, at most <see cref="Diagnostics.MaxEntries"/>.</summary>
public class BoundedDiagnosticsTests
{
    [Fact]
    public void AMessageRepeatedInOneSourceIsOneEntryWithItsCount()
    {
        var diagnostics = new Diagnostics();
        for (int line = 1; line <= 5; line++)
            diagnostics.Warn(new SourceLocation("a.css", line, 1), "'{0}' is not a property the engine supports; ignored", "-webkit-box-orient");
        diagnostics.Warn(new SourceLocation("b.css", 1, 1), "'{0}' is not a property the engine supports; ignored", "-webkit-box-orient");
        diagnostics.Warn(new SourceLocation("a.css", 9, 1), "'-webkit-box-orient' is not a property the engine supports; ignored");
        diagnostics.Error(new SourceLocation("a.css", 10, 1), "'-webkit-box-orient' is not a property the engine supports; ignored");
        diagnostics.Error(new SourceLocation("a.css", 11, 1), "'-webkit-box-orient' is not a property the engine supports; ignored");

        Assert.Equal(4, diagnostics.Count);
        Assert.Equal(2, diagnostics.Errors);
        Assert.Equal("a.css:1:1: warning: '-webkit-box-orient' is not a property the engine supports; ignored (and 4 more times in this source)", diagnostics[0].ToString());
        Assert.Equal((0, "b.css"), (diagnostics[1].Repeats, diagnostics[1].Location.Source));
        Assert.Equal(1, diagnostics[3].Repeats);
    }

    [Fact]
    public void APageOfDistinctUnsupportedDeclarationsKeepsAtMostTheCap()
    {
        var css = new System.Text.StringBuilder();
        for (int i = 0; i < 100_000; i++)
            css.Append(".a { -x-unknown-").Append(i).Append(": 1; color: #123456; -webkit-box-orient: vertical; }\n");
        var diagnostics = new Diagnostics();
        Css.CssStyleSheet.Parse(css.ToString(), "big.css", Css.CssOrigin.Author, new AtomTable(), diagnostics);
        Assert.Equal(Diagnostics.MaxEntries, diagnostics.Count);
        Assert.Equal(100_000 + 1 - Diagnostics.MaxEntries, diagnostics.Dropped);
        int repeats = 0;
        foreach (Diagnostic diagnostic in diagnostics)
            repeats += diagnostic.Repeats;
        Assert.Equal(100_000 - 1, repeats);                 // -webkit-box-orient's, all in its one entry
    }
}
