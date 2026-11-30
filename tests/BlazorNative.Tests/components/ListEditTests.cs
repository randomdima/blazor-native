using System.Text;
using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Tests.Components;
using Microsoft.AspNetCore.Components;

namespace BlazorNative.Tests;

/// <summary>
/// DomRenderer's list edits (Performance-Plan.md P7): inserts, removals and keyed moves in a long list leave the DOM in
/// the component's order, as the direct API builds it, with rows as elements and as components (some rendering
/// nothing, some two rows) between static markup.
/// </summary>
[Collection(TextPorts.Collection)]
public class ListEditTests
{
    private const string Shell = """
        <!DOCTYPE html>
        <html><head><style>body { margin: 0; }</style></head><body><div id="app"></div><ul id="direct"></ul></body></html>
        """;

    private const int Rows = 1500;

    private sealed class List(Document document, DocumentView view, KeyedRows component, KeyedRows.RowKind kind)
    {
        public Document Document => document;
        public DocumentView View => view;
        public KeyedRows Component => component;
        public List<int> Keys = [];
        public HashSet<int> Hidden = [];
        private int _next = Rows;

        public int[] NewKeys(int count) => Enumerable.Range((_next += count) - count, count).ToArray();

        /// <summary>Renders the keys and hidden rows as they are now, and checks the DOM against the direct API's.</summary>
        public void Check(string step)
        {
            Task shown = component.Show(Keys, Hidden);
            Assert.True(shown.IsCompletedSuccessfully, $"{step}: {shown.Exception}");
            Element direct = document.GetElementById("direct");
            direct.TextContent = "";
            direct.AppendChild(Row("first", "head"));
            foreach (int key in Keys)
            {
                if (kind == KeyedRows.RowKind.Element)
                    direct.AppendChild(Row($"Row {key}"));
                else if (!Hidden.Contains(key))
                {
                    Element row = Row($"Row {key}");
                    Element tag = document.CreateElement("span");
                    tag.SetAttribute("class", "tag");
                    tag.AppendChild(document.CreateText("new"));
                    row.AppendChild(tag);
                    direct.AppendChild(row);
                    if (kind == KeyedRows.RowKind.ComponentPair)
                        direct.AppendChild(Row($"Pair {key}", "pair"));
                }
            }
            direct.AppendChild(Row("last", "tail"));
            Assert.Equal(Markup(direct), Markup(document.GetElementById("rows")));
            Assert.NotEqual(ViewChange.None, view.Update(400, 300));
        }

        private Element Row(string text, string cls = null)
        {
            Element li = document.CreateElement("li");
            if (cls != null)
                li.SetAttribute("class", cls);
            li.AppendChild(document.CreateText(text));
            return li;
        }
    }

    private static async Task<List> Render(KeyedRows.RowKind kind)
    {
        (Document document, DocumentView view) = HitTestTests.Page(Shell);
        var renderer = new DomRenderer(document);
        KeyedRows component = null;
        await renderer.AddComponentAsync<KeyedRows>(document.GetElementById("app"), ParameterView.FromDictionary(new Dictionary<string, object>
        {
            ["Rows"] = kind, ["Ready"] = (Action<KeyedRows>)(c => component = c),
        }));
        Assert.NotNull(component);
        view.Update(400, 300);
        return new List(document, view, component, kind);
    }

    /// <summary>The element's content as markup, adjacent texts joined, white space collapsed and trimmed: Razor splits and pads texts where the direct API need not.</summary>
    private static string Markup(Element element)
    {
        var text = new StringBuilder();
        var pending = new StringBuilder();
        Append(element);
        return text.ToString();

        void Append(Element parent)
        {
            for (Node child = parent.FirstChild; child != null; child = child.NextSibling)
            {
                if (child is TextNode t)
                {
                    pending.Append(t.Data);
                    continue;
                }
                Flush();
                if (child is not Element e)
                    continue;
                text.Append('<').Append(e.Document.Atoms.Name(e.Tag));
                for (int i = 0; i < e.AttributeCount; i++)
                    text.Append(' ').Append(e.Document.Atoms.Name(e.AttributeName(i))).Append("=\"").Append(e.AttributeValue(i)).Append('"');
                text.Append('>');
                Append(e);
                Flush();
                text.Append("</").Append(e.Document.Atoms.Name(e.Tag)).Append('>');
            }
        }

        void Flush()
        {
            text.Append(string.Join(' ', pending.ToString().Split((char[])[' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries)));
            pending.Clear();
        }
    }

    [Theory]
    [InlineData(KeyedRows.RowKind.Element)]
    [InlineData(KeyedRows.RowKind.Component)]
    [InlineData(KeyedRows.RowKind.ComponentPair)]
    public async Task InsertsRemovalsAndKeyedMovesInALongListKeepTheDomInTheComponentsOrder(KeyedRows.RowKind kind)
    {
        List list = await Render(kind);
        var random = new Random(5);
        List<int> keys = list.Keys;

        keys.AddRange(Enumerable.Range(0, Rows));
        list.Check("filled");
        keys.InsertRange(0, list.NewKeys(40));
        list.Check("inserted at the start");
        keys.InsertRange(keys.Count / 2, list.NewKeys(40));
        list.Check("inserted in the middle");
        keys.AddRange(list.NewKeys(40));
        list.Check("inserted at the end");
        keys.RemoveRange(keys.Count - 30, 30);
        keys.RemoveRange(keys.Count / 2, 30);
        keys.RemoveRange(0, 30);
        list.Check("removed at the end, in the middle and at the start");
        keys.Insert(0, list.NewKeys(1)[0]);
        keys.Insert(keys.Count / 3, list.NewKeys(1)[0]);
        keys.RemoveAt(keys.Count - 1);
        list.Check("one inserted at the start, one in the middle, the last removed");

        keys.Reverse();
        list.Check("reversed");
        (keys[3], keys[^4]) = (keys[^4], keys[3]);
        list.Check("two far apart swapped");
        int last = keys[^1];
        keys.RemoveAt(keys.Count - 1);
        keys.Insert(0, last);
        int first = keys[1];
        keys.RemoveAt(1);
        keys.Add(first);
        list.Check("the last moved to the start, the second to the end");
        Shuffle(keys, random);
        list.Check("shuffled");

        // Rows that render nothing among the others: inserts next to them, moves across them.
        for (int i = 0; i < keys.Count; i += 3)
            list.Hidden.Add(keys[i]);
        list.Check("every third hidden");
        for (int i = 6; i < 600; i += 9)
            keys.Insert(i, list.NewKeys(1)[0]);
        keys.RemoveRange(700, 50);
        list.Check("inserted after hidden rows, a range removed");
        foreach (int key in list.Hidden.Where((_, i) => i % 2 == 0).ToList())
            list.Hidden.Remove(key);
        list.Check("half the hidden rows shown in place, after rows inserted before them");
        keys.Reverse(100, 400);
        list.Check("a part reversed across hidden rows");
        list.Hidden.Clear();
        Shuffle(keys, random);
        list.Check("shown again and shuffled");

        for (int round = 0; round < 3; round++)
        {
            for (int i = 0; i < 100; i++)
                keys.RemoveAt(random.Next(keys.Count));
            foreach (int key in list.NewKeys(100))
                keys.Insert(random.Next(keys.Count + 1), key);
            int start = random.Next(keys.Count - 200);
            List<int> part = keys.GetRange(start, 200);
            Shuffle(part, random);
            keys.RemoveRange(start, 200);
            keys.InsertRange(start, part);
            list.Check($"mixed round {round}");
        }

        keys.Clear();
        list.Check("emptied");
        keys.AddRange(list.NewKeys(200));
        list.Check("filled again");
    }

    private static void Shuffle(List<int> keys, Random random)
    {
        int[] shuffled = keys.ToArray();
        random.Shuffle(shuffled);
        keys.Clear();
        keys.AddRange(shuffled);
    }

    [Fact]
    public async Task AKeyedMoveKeepsTheRowsElementsAndTheirHandlers()
    {
        List list = await Render(KeyedRows.RowKind.Element);
        list.Keys.AddRange(Enumerable.Range(0, Rows));
        list.Check("filled");
        Element rows = list.Document.GetElementById("rows");
        var before = new Dictionary<string, Element>();
        for (Element li = rows.FirstElementChild; li != null; li = li.NextElementSibling)
            before[li.TextContent] = li;

        Shuffle(list.Keys, new Random(9));
        list.Check("shuffled");
        for (Element li = rows.FirstElementChild; li != null; li = li.NextElementSibling)
            Assert.Same(before[li.TextContent], li);                            // moved, not made again

        Element third = rows.FirstElementChild.NextElementSibling.NextElementSibling.NextElementSibling;
        Layout.LayoutRect box = list.View.Layout.BoxOf(third);
        var interaction = new Interaction(list.View, list.View.Style);
        int x = (box.X + box.Width / 2) / 64, y = (box.Y + box.Height / 2) / 64;
        interaction.PointerDown(Interaction.PrimaryButton, x, y);
        interaction.PointerUp(Interaction.PrimaryButton, x, y);
        Assert.Equal(list.Keys[2], list.Component.Clicked);
    }
}
