using BlazorNative.Components;
using BlazorNative.Dom;
using BlazorNative.Parsing;
using BlazorNative.Tests.Components;
using Microsoft.AspNetCore.Components;

namespace BlazorNative.Tests;

/// <summary>
/// The mutation feed under Razor's edits (Mirror-Plan.md N4): a page rendered by <see cref="DomRenderer"/> from a model
/// changed at random (keyed items inserted, removed and moved, attributes on and off, text, markup, bound values), and
/// its controls changed as the person changes them, replays into an equal document after every render.
/// </summary>
public class MutationFeedRazorTests
{
    private static readonly string[] Texts = ["", "a", "two words", "😀 wide", "line\nbreak"];
    private static readonly string[] Classes = [null, "x", "y z"];

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(6, true)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    public async Task RazorEditsReplay(int seed, bool subscribeAfterFirstRender)
    {
        var random = new Random(seed);
        var diagnostics = new Diagnostics();
        Document document = MarkupParser.Parse("<!DOCTYPE html><html><head></head><body><div id=\"app\"></div></body></html>", "feed.html", new AtomTable(), diagnostics);
        MutationFeed feed = subscribeAfterFirstRender ? null : MutationFeed.Subscribe(document);
        FeedReplica replica = feed == null ? null : new FeedReplica(feed);
        using var renderer = new DomRenderer(document);
        FeedProbe probe = null;
        await renderer.AddComponentAsync<FeedProbe>(document.GetElementById("app"), ParameterView.FromDictionary(new Dictionary<string, object>
        {
            ["Ready"] = (Action<FeedProbe>)(c => probe = c),
        }));
        Assert.NotNull(probe);
        feed ??= MutationFeed.Subscribe(document);
        replica ??= new FeedReplica(feed);
        try
        {
            for (int render = 0; render < 300; render++)
            {
                for (int edits = random.Next(1, 6); edits > 0; edits--)
                    Edit(probe, random);
                Task shown = probe.Show();
                Assert.True(shown.IsCompletedSuccessfully, shown.Exception?.ToString());
                if (random.Next(3) == 0)
                    Type(document, random);
                MutationFeedTests.Check(feed, replica, $"seed {seed}, render {render}");
            }
        }
        finally
        {
            feed.Dispose();
        }
    }

    private static T Pick<T>(Random random, IReadOnlyList<T> items) => items[random.Next(items.Count)];

    private static void Edit(FeedProbe probe, Random random)
    {
        List<FeedProbe.Item> items = probe.Items;
        FeedProbe.Item item = items.Count > 0 ? Pick(random, items) : null;
        switch (random.Next(12))
        {
            case 0 or 1:
                items.Insert(random.Next(items.Count + 1), new FeedProbe.Item { Text = Pick(random, Texts), Class = Pick(random, Classes), Flag = random.Next(2) == 0 });
                break;
            case 2 when item != null:
                items.Remove(item);
                break;
            case 3 when item != null:
                items.Remove(item);
                items.Insert(random.Next(items.Count + 1), item);
                break;
            case 4 when item != null:
                item.Text = Pick(random, Texts);
                break;
            case 5 when item != null:
                item.Class = Pick(random, Classes);
                item.Flag = !item.Flag;
                break;
            case 6 when item != null:
                item.Markup = !item.Markup;
                break;
            case 7 when item != null:
                item.Value = Pick(random, Texts);
                break;
            case 8 when item != null:
                item.Checked = !item.Checked;
                item.Choice = Pick(random, new[] { "a", "b", "c" });
                break;
            case 9 when item != null:
                if (item.Children.Count > 0 && random.Next(2) == 0)
                    item.Children.RemoveAt(random.Next(item.Children.Count));
                else
                    item.Children.Insert(random.Next(item.Children.Count + 1), Pick(random, Texts));
                break;
            case 10:
                probe.Title = Pick(random, Texts);
                probe.Class = Pick(random, Classes);
                break;
            case 11 when items.Count > 1:
                (items[0], items[^1]) = (items[^1], items[0]);
                break;
        }
    }

    /// <summary>Changes a control as the person does, between renders: typing, checking, choosing.</summary>
    private static void Type(Document document, Random random)
    {
        var controls = new List<FormControl>();
        Collect(document.DocumentElement);
        if (controls.Count == 0)
            return;
        FormControl control = Pick(random, controls);
        if (control.IsText)
        {
            control.Select(random.Next(control.Value.Length + 1));
            control.Insert(Pick(random, Texts));
        }
        else if (control.Kind == ControlKind.Checkbox)
            control.Checked = !control.Checked;
        else if (control.Kind == ControlKind.Select && control.NextOption(null) is { } first)
            control.Choose(random.Next(2) == 0 ? first : control.NextOption(first) ?? first);

        void Collect(Element element)
        {
            if (element.Control is { } found)
                controls.Add(found);
            for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                Collect(child);
        }
    }
}
