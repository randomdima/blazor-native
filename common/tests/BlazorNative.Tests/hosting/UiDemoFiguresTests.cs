using System.Text;
using System.Text.RegularExpressions;
using BlazorNative.Dom;
using Xunit.Abstractions;

namespace BlazorNative.Tests;

/// <summary>
/// UiDemo's Tests tab, the benchmark (CLAUDE.md): every scenario opened and each of its buttons pressed, with the pointer
/// scenario's moves by pointer and by key, and the figures the tab shows for each, written to
/// .tmp/uidemo-figures.txt with the times masked: what a change to the demo's plumbing must leave as it was
/// (Hosting-Model-Plan.md HM8 compared them so).
/// </summary>
[Collection(TextPorts.Collection)]
public partial class UiDemoFiguresTests(ITestOutputHelper output)
{
    [Fact]
    public void EveryScenarioShowsItsFigures()
    {
        using var demo = new Demo();
        demo.Click(demo.Id("tab-tests"));
        var figures = new StringBuilder();
        foreach (Element scenario in demo.Class("scenario").ToList())
        {
            string id = scenario.GetAttribute(demo.Document.Atoms.Intern("id"))!["scenario-".Length..];
            demo.Click(scenario);
            Record(demo, figures);
            Element body = demo.Id("test-" + id);
            foreach (string button in Buttons(demo, body))
            {
                demo.Click(demo.Id(button));
                Record(demo, figures);
            }
            if (id == "pointer")
                Pointer(demo, figures);
        }
        string path = Repository.Path(".tmp", "uidemo-figures.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, figures.ToString());
        output.WriteLine(figures.ToString());
    }

    /// <summary>The pointer scenario's moves: a zone hovered by pure CSS, then inline styles by pointer and by key.</summary>
    private static void Pointer(Demo demo, StringBuilder figures)
    {
        Element area = demo.Id("ptrarea");
        demo.Click(demo.Id("ptr-css"));
        Record(demo, figures);
        Layout.LayoutRect box = demo.View.Layout.BoxOf(area);
        demo.Interaction.PointerMove(box.X / 64 + 20, box.Y / 64 + 20);
        demo.Frame();
        demo.Interaction.PointerMove(box.X / 64 + box.Width / 128, box.Y / 64 + box.Height / 128);
        Record(demo, figures);
        demo.Click(demo.Id("ptr-inline"));
        Record(demo, figures);
        demo.Interaction.PointerMove(box.X / 64 + 30, box.Y / 64 + 30);
        Record(demo, figures);
        demo.Interaction.Focus(area, visible: true);
        demo.Press(UiKey.ArrowRight);
        Record(demo, figures);
        demo.Press(UiKey.ArrowDown);
        Record(demo, figures);
    }

    private static IEnumerable<string> Buttons(Demo demo, Element body)
    {
        var ids = new List<string>();
        foreach (Element e in Tree.Elements(body, "body").Select(e => e.Element))
        {
            if (e.Tag == KnownAtoms.Button && e.GetAttribute(demo.Document.Atoms.Intern("id")) is { Length: > 0 } id && !id.StartsWith("ptr-", StringComparison.Ordinal))
                ids.Add(id);
        }
        return ids;
    }

    /// <summary>The figures shown once the change's update ran and the next frame showed them, times masked.</summary>
    private static void Record(Demo demo, StringBuilder figures)
    {
        demo.Frame();
        demo.Frame();
        Element costs = demo.Id("costs");
        figures.AppendLine(Milliseconds().Replace(Collapse(costs.TextContent), "# ms"));
    }

    private static string Collapse(string text) => Whitespace().Replace(text, " ").Trim();

    [GeneratedRegex(@"[0-9.]+ ms")]
    private static partial Regex Milliseconds();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
