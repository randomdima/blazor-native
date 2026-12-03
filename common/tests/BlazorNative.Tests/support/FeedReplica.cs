using System.Text;
using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary>
/// A document rebuilt from a <see cref="MutationFeed"/>'s records alone, as a mirror's applier will (Mirror-Plan.md N4):
/// its own atom table, names crossing as strings, nodes by the feed's ids.
/// </summary>
internal sealed class FeedReplica
{
    private readonly AtomTable _sourceAtoms;
    private readonly Dictionary<int, Node> _nodes = [];

    public FeedReplica(MutationFeed feed)
    {
        _sourceAtoms = feed.Document.Atoms;
        Document = new Document(new AtomTable());
        _nodes[MutationFeed.DocumentId] = Document;
    }

    public Document Document { get; }

    /// <summary>The ids the replica knows: after a take, the feed's <see cref="MutationFeed.KnownNodes"/>.</summary>
    public int Known => _nodes.Count;

    public int Applied { get; private set; }

    public void Apply(ReadOnlySpan<Mutation> records)
    {
        foreach (ref readonly Mutation record in records)
        {
            Apply(record);
            Applied++;
        }
    }

    private void Apply(in Mutation record)
    {
        switch (record.Kind)
        {
            case MutationKind.CreateElement:
                Add(record.Node, Document.CreateElement(Name(record.Name)));
                break;
            case MutationKind.CreateText:
                Add(record.Node, Document.CreateText(record.Value));
                break;
            case MutationKind.CreateComment:
                Add(record.Node, Document.CreateComment(record.Value));
                break;
            case MutationKind.Insert:
                ((ParentNode)_nodes[record.Parent]).InsertBefore(_nodes[record.Node], record.Other == 0 ? null : _nodes[record.Other]);
                break;
            case MutationKind.Remove:
                Node removed = _nodes[record.Node];
                removed.Parent.RemoveChild(removed);
                break;
            case MutationKind.SetAttribute:
                Element(record).SetAttribute(Name(record.Name), record.Value);
                break;
            case MutationKind.RemoveAttribute:
                Assert.True(Element(record).RemoveAttribute(Name(record.Name)), $"{record}: no such attribute");
                break;
            case MutationKind.SetText:
                ((TextNode)_nodes[record.Node]).Data = record.Value;
                break;
            case MutationKind.SetValue:
                Element(record).Control.Value = record.Value;
                break;
            case MutationKind.Check or MutationKind.Uncheck:
                Element(record).Control.Checked = record.Kind == MutationKind.Check;
                break;
            case MutationKind.Select:
                Element(record).Control.SelectRange(record.Anchor, record.Focus);
                break;
            case MutationKind.ChooseOption:
                Element(record).Control.Choose((Element)_nodes[record.Other]);
                break;
            case MutationKind.Release:
                Assert.True(_nodes.Remove(record.Node), $"{record}: not known");
                break;
            default:
                throw new InvalidOperationException(record.ToString());
        }
    }

    private void Add(int id, Node node) => Assert.True(_nodes.TryAdd(id, node), $"id {id} given twice");

    private Element Element(in Mutation record) => (Element)_nodes[record.Node];

    private string Name(int atom) => _sourceAtoms.Name(atom);

    /// <summary>
    /// The tree under <paramref name="node"/> as text, with what a mirror must carry: tags, attributes in order, text,
    /// comments, and each control's value, checkedness, selection and chosen option. Asking makes the controls.
    /// </summary>
    public static string Describe(Node node)
    {
        var text = new StringBuilder();
        Append(node, 0);
        return text.ToString();

        void Append(Node node, int depth)
        {
            text.Append(' ', 2 * depth);
            switch (node)
            {
                case TextNode t:
                    text.Append('"').Append(t.Data).Append("\"\n");
                    return;
                case Comment c:
                    text.Append("<!--").Append(c.Data).Append("-->\n");
                    return;
                case Element e:
                    text.Append('<').Append(e.Document.Atoms.Name(e.Tag));
                    for (int i = 0; i < e.AttributeCount; i++)
                        text.Append(' ').Append(e.Document.Atoms.Name(e.AttributeName(i))).Append("=\"").Append(e.AttributeValue(i)).Append('"');
                    text.Append('>');
                    if (e.Control is { } control)
                    {
                        text.Append(" {").Append(control.Kind).Append(" value \"").Append(control.Value).Append('"');
                        if (control.Kind is ControlKind.Checkbox or ControlKind.Radio)
                            text.Append(control.Checked ? " checked" : " unchecked");
                        if (control.IsText)
                            text.Append(" selection ").Append(control.Anchor).Append("..").Append(control.Focus);
                        if (control.Kind == ControlKind.Select)
                            text.Append(" option ").Append(control.SelectedIndex);
                        text.Append('}');
                    }
                    text.Append('\n');
                    break;
                default:
                    text.Append("#document\n");
                    break;
            }
            for (Node child = ((ParentNode)node).FirstChild; child != null; child = child.NextSibling)
                Append(child, depth + 1);
        }
    }
}
