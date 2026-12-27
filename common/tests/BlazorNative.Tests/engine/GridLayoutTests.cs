using System.Collections;
using System.Reflection;
using System.Text;
using BlazorNative.Dom;
using BlazorNative.Layout;

namespace BlazorNative.Tests;

/// <summary>What a pass over grids allocates and keeps (Memory-Plan.md ME19); their geometry is the reference pages' (65–68).</summary>
[Collection(TextPorts.Collection)]
public class GridLayoutTests
{
    private const string Style = """
        body { margin: 0 }
        .outer { display: grid; grid-template-columns: repeat(auto-fit, minmax(60px, 1fr)); gap: 4px }
        .areas { display: grid; grid-template-areas: "head head" "side main"; grid-template-columns: auto 1fr; justify-content: center }
        .head { grid-area: head } .main { grid-area: main }
        .flow { display: grid; grid-auto-flow: column dense; grid-template-rows: 10px fit-content(20px) auto; grid-auto-columns: min-content max-content }
        .wide { grid-column: span 2 } .locked { grid-row: 2 } .back { grid-column: -2 / span 2; grid-row: 1 }
        .shrink { display: inline-grid; grid-template-columns: auto minmax(min-content, 1fr) 20% }
        i { display: block; width: 10px; height: 8px }
        """;

    private static string Page(int items)
    {
        var body = new StringBuilder("""<div class="outer">""");
        for (int i = 0; i < items; i++)
        {
            body.Append($"""
                <div class="areas"><div class="head"><i></i></div><div class="main"><div class="flow"><div class="wide"><i></i></div><div class="locked"><i></i></div><div><i></i></div><div class="wide"><i></i></div></div></div><div><i></i></div></div>
                <div class="{(i % 3 == 0 ? "wide" : "back")}"><div class="shrink"><div class="wide"><i></i></div><div><i></i></div><div><i></i></div><div class="wide"><i></i></div></div></div>
                """);
        }
        return $"<!DOCTYPE html><html><head><style>{Style}</style></head><body id=\"body\">{body}</div></body></html>";
    }

    /// <summary>Tracks, items and their placement were made anew by every pass, for each grid and each time it was measured: a page that kept laying out made garbage by the MiB a second.</summary>
    [Fact]
    public void APassOverGridsAllocatesNothingOnceWarm()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Page(12));
        for (int i = 0; i < 3; i++)
            view.Layout.Layout(document, 400, 300);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10; i++)
            view.Layout.Layout(document, 400, 300);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>What the scratch grew to for a page's grids goes once they are gone, and it holds nothing between passes.</summary>
    [Fact]
    public void TheScratchLetsGoOfGridsThatAreGone()
    {
        (Document document, DocumentView view) = MarkupPage.Load(Page(400));
        (int held, int room) = Scratch(view);
        Assert.Equal(0, held);
        Assert.True(room >= 800, $"{room} entries");
        Element body = document.GetElementById("body")!;
        body.RemoveChild(body.FirstElementChild!);
        for (int i = 0; i < 2; i++)
            view.Layout.Layout(document, 400, 300);
        (held, room) = Scratch(view);
        Assert.Equal(0, held);
        Assert.InRange(room, 0, 64);
    }

    /// <summary>The entries in the scratch's collections of every depth, and the most any has room for.</summary>
    private static (int Held, int Room) Scratch(DocumentView view)
    {
        const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        int held = 0, room = 0;
        foreach (object scratch in (IEnumerable)typeof(GridLayout).GetField("_scratch", Fields)!.GetValue(view.Layout.GridItems)!)
        {
            foreach (FieldInfo field in scratch.GetType().GetFields(Fields).Where(f => f.FieldType.IsGenericType))
            {
                object collection = field.GetValue(scratch)!;
                held += (int)field.FieldType.GetProperty("Count")!.GetValue(collection)!;
                room = Math.Max(room, (int)field.FieldType.GetProperty("Capacity")!.GetValue(collection)!);
            }
        }
        return (held, room);
    }
}
