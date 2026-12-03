using BlazorNative.Dom;
using BlazorNative.Parsing;

namespace BlazorNative.Tests;

/// <summary>
/// The mutation feed (Mirror-Plan.md N4, ER10): a document replayed from its records into another equals it after
/// random edits of its tree, attributes, text and controls, subscribed from the start or part way, taken at any point;
/// ids stay with moved nodes and are released with removed ones; off, nothing is known or recorded.
/// </summary>
public class MutationFeedTests
{
    private const string Page = """
        <!DOCTYPE html>
        <html><head><title>feed</title></head><body class="page">
        <!-- a comment -->
        <p id="intro">Some <b>bold</b> text</p>
        <form><input value="typed" /><input type="checkbox" checked="" /><input type="radio" name="r" checked="" /><input type="radio" name="r" />
        <textarea>
        lines</textarea>
        <select><option value="a">A</option><optgroup label="g"><option selected="">B</option><option value="c" disabled="">C</option></optgroup></select></form>
        <ul><li>one</li><li>two</li></ul>
        </body></html>
        """;

    internal static Document Parse()
    {
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse(Page, "feed.html", new AtomTable(), diagnostics);
        Assert.True(document != null, string.Join("\n", diagnostics));
        return document;
    }

    [Fact]
    public void RandomEditsReplay()
    {
        for (int seed = 0; seed < 200; seed++)
        {
            var random = new Random(seed);
            Document document = Parse();
            var editor = new Editor(document, random);
            for (int i = random.Next(0, 3) * random.Next(0, 60); i > 0; i--)       // part way: a third of the seeds from the start
                editor.Step();
            using MutationFeed feed = MutationFeed.Subscribe(document);
            var replica = new FeedReplica(feed);
            for (int step = 0; step < 400; step++)
            {
                editor.Step();
                if (random.Next(6) == 0)
                    Check(feed, replica, $"seed {seed}, step {step}");
            }
            Check(feed, replica, $"seed {seed}, end");
        }
    }

    [Fact]
    public void UnsubscribedNodesHaveNoIds()
    {
        var random = new Random(7);
        Document document = Parse();
        var editor = new Editor(document, random);
        MutationFeed feed = MutationFeed.Subscribe(document);
        Assert.Throws<InvalidOperationException>(() => MutationFeed.Subscribe(document));
        for (int step = 0; step < 300; step++)
            editor.Step();
        Assert.True(feed.Pending > 0);
        feed.Dispose();
        Assert.False(feed.Subscribed);
        Assert.Equal(0, feed.Pending);
        Assert.All(editor.AllNodes(), node => Assert.Equal(0, node.FeedId));
        for (int step = 0; step < 300; step++)
            editor.Step();
        Assert.All(editor.AllNodes(), node => Assert.Equal(0, node.FeedId));
        Assert.Equal(0, feed.Pending);

        using MutationFeed again = MutationFeed.Subscribe(document);
        var replica = new FeedReplica(again);
        for (int step = 0; step < 300; step++)
            editor.Step();
        Check(again, replica, "subscribed again");
    }

    [Fact]
    public void IdsStayWithMovedNodesAndGoWithRemovedOnes()
    {
        Document document = Parse();
        using MutationFeed feed = MutationFeed.Subscribe(document);
        Assert.Equal(MutationFeed.DocumentId, feed.IdOf(document));
        Element list = document.GetElementById("intro").Parent.LastElementChildOf();
        Element first = list.FirstElementChild, second = first.NextElementSibling;
        int id = feed.IdOf(first);
        Assert.NotEqual(0, id);
        Assert.Same(first, feed.NodeOf(id));
        feed.Take();

        list.AppendChild(first);                                            // a move: removed and inserted, its id kept
        list.RemoveChild(second);
        Assert.Equal(id, feed.IdOf(first));
        int secondId = feed.IdOf(second);
        ReadOnlySpan<Mutation> records = feed.Take();
        Assert.Equal(new[] { MutationKind.Remove, MutationKind.Insert, MutationKind.Remove, MutationKind.Release, MutationKind.Release },
            Kinds(records));                                                // the removed item and its text
        Assert.Equal(secondId, records[3].Node);
        Assert.Equal(0, feed.IdOf(second));
        Assert.Null(feed.NodeOf(secondId));
        Assert.Equal(id, feed.IdOf(first));

        list.AppendChild(second);                                           // back after its release: new, with its text
        records = feed.Take();
        Assert.Equal(new[] { MutationKind.CreateElement, MutationKind.CreateText, MutationKind.Insert, MutationKind.Insert }, Kinds(records));
        Assert.Equal(CountNodes(document), feed.KnownNodes);

        Document other = Parse();
        Assert.Equal(0, feed.IdOf(other.DocumentElement));
    }

    private static MutationKind[] Kinds(ReadOnlySpan<Mutation> records) => records.ToArray().Select(r => r.Kind).ToArray();

    /// <summary>
    /// Tech-Debt S94: a select's value asked for before its options resolves at the take after an option of that value
    /// appears, reported as a choice, so the replica holds the same option however the two sides' reads fall, even when a
    /// second option of that value comes before the first later.
    /// </summary>
    [Fact]
    public void ASelectsValueAskedForResolvesAtTheTakeToOneOptionOnBothSides()
    {
        Document document = Parse();
        using MutationFeed feed = MutationFeed.Subscribe(document);
        var replica = new FeedReplica(feed);
        replica.Apply(feed.Take());
        Element body = document.GetElementById("intro").Parent as Element;
        Element select = document.CreateElement("select");
        body.AppendChild(select);
        select.Control.Value = "x";                                         // before its options, as Razor sets it
        replica.Apply(feed.Take());
        Element Option(string label)
        {
            Element option = document.CreateElement("option");
            option.SetAttribute("value", "x");
            option.AppendChild(document.CreateText(label));
            return option;
        }
        Element late = Option("late"), early = Option("early");
        select.AppendChild(late);
        ReadOnlySpan<Mutation> records = feed.Take();
        Assert.Equal(MutationKind.ChooseOption, records[^1].Kind);          // resolved at the take, after the option's insertion
        replica.Apply(records);
        select.InsertBefore(early, late);                                   // an earlier option of the value, read first by the replica
        replica.Apply(feed.Take());
        Element replicaSelect = Tree.Elements(replica.Document.DocumentElement!, "html:0").Select(e => e.Element).Last(e => e.Tag == replica.Document.Atoms.Intern("select"));
        Assert.Equal("late", FormControl.LabelOf(replicaSelect.Control.SelectedOption));
        Assert.Same(late, select.Control.SelectedOption);
        Assert.Equal(FeedReplica.Describe(document), FeedReplica.Describe(replica.Document));
    }

    [Fact]
    public void OffTheFeedReportsNothing()
    {
        var random = new Random(3);
        Document document = Parse();
        var editor = new Editor(document, random);
        for (int step = 0; step < 300; step++)
            editor.Step();
        Assert.Null(document.Feed);
        Assert.All(editor.AllNodes(), node => Assert.Equal(0, node.FeedId));
    }

    [Fact]
    public void OnTheFeedAllocatesNothingPerEditOnceWarm()
    {
        Document document = Parse();
        using MutationFeed feed = MutationFeed.Subscribe(document);
        Element intro = document.GetElementById("intro");
        Element list = intro.Parent.LastElementChildOf();
        var text = (TextNode)intro.FirstChild;
        FormControl field = ((Element)intro.Parent.FirstElementChild.NextElementSibling.FirstChild).Control;
        string[] values = ["one", "two"];
        void Edits(int i)
        {
            string value = values[i & 1];
            intro.SetAttribute(KnownAtoms.Title, value);
            text.Data = value;
            list.AppendChild(list.FirstChild);
            field.SelectRange(0, i % 3);
            if ((i & 15) == 0)
                feed.Take();
        }
        for (int i = 0; i < 4096; i++)
            Edits(i);
        feed.Take();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 4096; i++)
            Edits(i);
        feed.Take();
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>Takes the feed's records, applies them to the replica, and compares the two documents and what each knows.</summary>
    internal static void Check(MutationFeed feed, FeedReplica replica, string context)
    {
        replica.Apply(feed.Take());
        string expected = FeedReplica.Describe(feed.Document), actual = FeedReplica.Describe(replica.Document);
        if (expected != actual)
            Assert.Fail($"{context}: the replica differs\nexpected:\n{expected}\nactual:\n{actual}");
        Assert.Equal(CountNodes(feed.Document), feed.KnownNodes);
        Assert.Equal(feed.KnownNodes, replica.Known);
    }

    internal static int CountNodes(Node node)
    {
        int count = 1;
        if (node is ParentNode parent)
        {
            for (Node child = parent.FirstChild; child != null; child = child.NextSibling)
                count += CountNodes(child);
        }
        return count;
    }

    /// <summary>
    /// Random edits through the DOM's API: nodes made, inserted, moved, removed (some kept and put back later, some
    /// changed while out of the tree, some put back inside a new subtree), attributes, text, and controls as the person
    /// and code change them.
    /// </summary>
    internal sealed class Editor(Document document, Random random)
    {
        private static readonly string[] Tags = ["div", "span", "p", "ul", "li", "b", "input", "input", "textarea", "select", "option", "optgroup"];
        private static readonly string[] Names = ["id", "class", "title", "type", "value", "checked", "name", "selected", "disabled", "data-x"];
        private static readonly string[] Values = ["", "a", "b", "c", "text", "checkbox", "radio", "password", "hidden", "button", "x y", "r"];
        private static readonly string[] Texts = ["", "a", "two words", "\n", "😀 wide", "line\nbreak"];

        private readonly List<Node> _kept = [];                             // removed, to be put back or changed

        public List<Node> AllNodes()
        {
            var nodes = new List<Node>();
            Collect(document, nodes);
            foreach (Node kept in _kept)
                Collect(kept, nodes);
            return nodes;
        }

        private static void Collect(Node node, List<Node> nodes)
        {
            nodes.Add(node);
            if (node is ParentNode parent)
            {
                for (Node child = parent.FirstChild; child != null; child = child.NextSibling)
                    Collect(child, nodes);
            }
        }

        private T Pick<T>(IReadOnlyList<T> items) => items[random.Next(items.Count)];

        /// <summary>A node to change: one in the tree mostly, one kept out of it at times.</summary>
        private List<Node> Candidates(bool kept)
        {
            var nodes = new List<Node>();
            if (kept && _kept.Count > 0)
                Collect(Pick(_kept), nodes);
            else
                Collect(document.DocumentElement, nodes);
            return nodes;
        }

        private Element PickElement(bool kept = false)
        {
            List<Element> elements = Candidates(kept).OfType<Element>().ToList();
            return elements.Count > 0 ? Pick(elements) : document.DocumentElement;
        }

        private Node PickMovable(bool kept = false)
        {
            List<Node> nodes = Candidates(kept).Where(n => n != document.DocumentElement && n.Parent != null).ToList();
            return nodes.Count > 0 ? Pick(nodes) : null;
        }

        private Element NewElement(int depth)
        {
            Element element = document.CreateElement(Pick(Tags));
            for (int i = random.Next(3); i > 0; i--)
                element.SetAttribute(Pick(Names), Pick(Values));
            // A control made, and changed, before it is in the tree: a select's value asked for before its options, as Razor does.
            if (random.Next(4) == 0 && element.Control is { } control && random.Next(2) == 0)
                control.Value = Pick(Values);
            for (int i = depth < 3 ? random.Next(3) : 0; i > 0; i--)
                element.AppendChild(NewNode(depth + 1));
            if (element.ControlState is { Kind: ControlKind.Select } select && select.NextOption(null) is { } option && random.Next(2) == 0)
                select.Choose(option);
            return element;
        }

        private Node NewNode(int depth) => random.Next(5) switch
        {
            0 => document.CreateText(Pick(Texts)),
            1 => document.CreateComment("c"),
            _ => NewElement(depth),
        };

        private void InsertSomewhere(Node node, bool kept = false)
        {
            Element parent = PickElement(kept);
            for (Node up = parent; up != null; up = up.Parent)
            {
                if (up == node)
                    return;                                                 // not into itself
            }
            Node reference = parent.FirstChild == null || random.Next(3) == 0 ? null : Child(parent, random.Next(CountChildren(parent)));
            parent.InsertBefore(node, reference);
        }

        private static int CountChildren(ParentNode parent)
        {
            int count = 0;
            for (Node child = parent.FirstChild; child != null; child = child.NextSibling)
                count++;
            return count;
        }

        private static Node Child(ParentNode parent, int index)
        {
            Node child = parent.FirstChild;
            for (; index > 0; index--)
                child = child.NextSibling;
            return child;
        }

        public void Step()
        {
            bool kept = _kept.Count > 0 && random.Next(5) == 0;
            switch (random.Next(16))
            {
                case 0 or 1:
                    InsertSomewhere(NewNode(0), kept);
                    break;
                case 2:
                    if (PickMovable(kept) is { } moved)
                        InsertSomewhere(moved);
                    break;
                case 3:
                    if (PickMovable() is { } removed)
                    {
                        removed.Parent.RemoveChild(removed);
                        if (random.Next(2) == 0)
                            _kept.Add(removed);
                    }
                    break;
                case 4:
                    if (_kept.Count > 0)
                    {
                        Node back = Pick(_kept);
                        _kept.Remove(back);
                        if (back.Parent == null)
                        {
                            if (random.Next(3) == 0)
                            {
                                Element wrapper = NewElement(2);            // a new subtree holding a known node
                                wrapper.AppendChild(back);
                                back = wrapper;
                            }
                            InsertSomewhere(back);
                        }
                    }
                    break;
                case 5 or 6:
                    PickElement(kept).SetAttribute(Pick(Names), Pick(Values));
                    break;
                case 7:
                {
                    Element element = PickElement(kept);
                    if (element.AttributeCount > 0)
                        element.RemoveAttribute(element.AttributeName(random.Next(element.AttributeCount)));
                    break;
                }
                case 8:
                    if (Candidates(kept).OfType<TextNode>().ToList() is { Count: > 0 } texts)
                        Pick(texts).Data = Pick(Texts);
                    break;
                case 9:
                {
                    Element element = PickElement(kept);
                    if (element != document.DocumentElement && random.Next(3) == 0)
                        element.TextContent = Pick(Texts);
                    break;
                }
                default:
                    EditControl(kept);
                    break;
            }
        }

        private void EditControl(bool kept)
        {
            List<FormControl> controls = Candidates(kept).OfType<Element>().Select(e => e.Control).Where(c => c != null).ToList();
            if (controls.Count == 0)
                return;
            FormControl control = Pick(controls);
            switch (random.Next(7))
            {
                case 0:
                    control.Value = Pick(Texts);
                    break;
                case 1:
                    control.Checked = random.Next(2) == 0;
                    break;
                case 2 when control.IsText:
                    control.SelectRange(random.Next(control.Value.Length + 1), random.Next(control.Value.Length + 1));
                    break;
                case 3 when control.IsText:
                    control.Select(random.Next(control.Value.Length + 1), extend: random.Next(2) == 0);
                    break;
                case 4 when control.IsText:
                    control.Insert(Pick(Texts));
                    break;
                case 5 when control.IsText:
                    control.Delete(forward: random.Next(2) == 0, word: random.Next(2) == 0);
                    break;
                case 6 when control.Kind == ControlKind.Select:
                    var options = new List<Element>();
                    foreach (Element option in control.Options())
                        options.Add(option);
                    if (options.Count > 0)
                        control.Choose(Pick(options));
                    break;
            }
        }
    }
}

internal static class FeedTestElements
{
    public static Element LastElementChildOf(this ParentNode parent) => parent.LastChild as Element ?? parent.LastChild?.PreviousElementSibling;
}
