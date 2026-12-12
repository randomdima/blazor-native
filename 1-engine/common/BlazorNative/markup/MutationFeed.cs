using System;
using System.Collections.Generic;

namespace BlazorNative.Dom
{
    /// <summary>What a <see cref="Mutation"/> records (Mirror-Plan.md N4).</summary>
    public enum MutationKind : byte
    {
        /// <summary>A new element <see cref="Mutation.Node"/>, its tag <see cref="Mutation.Name"/>; detached until inserted.</summary>
        CreateElement,

        /// <summary>A new text node <see cref="Mutation.Node"/>, its data <see cref="Mutation.Value"/>.</summary>
        CreateText,

        /// <summary>A new comment <see cref="Mutation.Node"/>, its data <see cref="Mutation.Value"/>.</summary>
        CreateComment,

        /// <summary><see cref="Mutation.Node"/> inserted into <see cref="Mutation.Parent"/> before <see cref="Mutation.Other"/> (0: at the end), taken from wherever it was.</summary>
        Insert,

        /// <summary><see cref="Mutation.Node"/> taken out of its parent: it keeps its id, and may be inserted again, until a <see cref="Release"/>.</summary>
        Remove,

        /// <summary>Attribute <see cref="Mutation.Name"/> of <see cref="Mutation.Node"/> set to <see cref="Mutation.Value"/>.</summary>
        SetAttribute,

        /// <summary>Attribute <see cref="Mutation.Name"/> of <see cref="Mutation.Node"/> removed.</summary>
        RemoveAttribute,

        /// <summary>Text node <see cref="Mutation.Node"/>'s data set to <see cref="Mutation.Value"/>.</summary>
        SetText,

        /// <summary>
        /// Form control <see cref="Mutation.Node"/>'s <see cref="FormControl.Value"/> set to <see cref="Mutation.Value"/>: a
        /// text control's text (the caret after it, as the setter puts it), a select's value asked for.
        /// </summary>
        SetValue,

        /// <summary>Checkbox or radio button <see cref="Mutation.Node"/> checked, as <see cref="FormControl.Checked"/> is set.</summary>
        Check,
        Uncheck,

        /// <summary>Text control <see cref="Mutation.Node"/>'s selection: from <see cref="Mutation.Anchor"/> to <see cref="Mutation.Focus"/>.</summary>
        Select,

        /// <summary>Select <see cref="Mutation.Node"/>'s option <see cref="Mutation.Other"/> chosen, as the person chooses (<see cref="FormControl.Choose"/>).</summary>
        ChooseOption,

        /// <summary>
        /// <see cref="Mutation.Node"/>, removed and not connected again by the take, is forgotten: its id may name a new
        /// node in a later take. One record per node of a removed subtree.
        /// </summary>
        Release,
    }

    /// <summary>
    /// One change of a document as its <see cref="MutationFeed"/> reports it: plain values, nodes by the feed's ids, names
    /// as atoms of the document's table. Which fields count depends on <see cref="Kind"/>.
    /// </summary>
    public readonly struct Mutation
    {
        internal Mutation(MutationKind kind, int node, int parent, int other, int name, string value, int anchor, int focus)
        {
            Kind = kind;
            Node = node;
            Parent = parent;
            Other = other;
            Name = name;
            Value = value;
            Anchor = anchor;
            Focus = focus;
        }

        public MutationKind Kind { get; }

        /// <summary>The node the change is to.</summary>
        public int Node { get; }

        /// <summary>An <see cref="MutationKind.Insert"/>'s new parent.</summary>
        public int Parent { get; }

        /// <summary>The sibling an <see cref="MutationKind.Insert"/> goes before (0: at the end); the option a <see cref="MutationKind.ChooseOption"/> chose.</summary>
        public int Other { get; }

        /// <summary>A created element's tag; an attribute's name.</summary>
        public int Name { get; }

        /// <summary>An attribute's value, a text node's or comment's data, a control's value.</summary>
        public string Value { get; }

        /// <summary>A <see cref="MutationKind.Select"/>'s anchor and focus, in UTF-16 positions.</summary>
        public int Anchor { get; }
        public int Focus { get; }

        public override string ToString() => $"{Kind} {Node} parent {Parent} other {Other} name {Name} value {Value} {Anchor}..{Focus}";
    }

    /// <summary>
    /// A document's changes as records that replay (Mirror-Plan.md N4, ER10): the tree (nodes created, inserted, removed),
    /// attributes, text, and form-control state (value, checkedness, a text control's selection, a select's choice). Off
    /// until <see cref="Subscribe"/>: then each mutation point costs one test of a field on the node it changes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The feed numbers the nodes it reports, the document <see cref="DocumentId"/>: an id is stable from the node's creation record to its
    /// <see cref="MutationKind.Release"/>. A node is known from the subscription (the document's tree then) or from being
    /// inserted into a known node, with its whole subtree, which the feed reports then as creation and insertion records:
    /// a subscriber starts from an empty document and the records alone. Every change to a known node is reported, also
    /// while it is out of the tree, so a node moved (removed, inserted again) keeps its id and its content need not be sent
    /// again. Removed nodes still out of the tree when the subscriber takes the records are released then, with their
    /// subtrees; released ids are reused by later takes.
    /// </para>
    /// <para>
    /// Not reported: what interaction keeps (hover, focus, <c>:target</c>, a select's open list, the caret's blink, a
    /// field's scroll), the doctype, and listeners. A control's state is reported from when the control is made, which is
    /// when something first asks for it (<see cref="Element.Control"/>): until then it is its attributes.
    /// </para>
    /// <para>One subscriber per document; one thread, the document's.</para>
    /// </remarks>
    public sealed class MutationFeed : IDisposable
    {
        /// <summary>The document's own id.</summary>
        public const int DocumentId = 1;

        private Mutation[] _records = new Mutation[64];
        private int _count;
        private Node[] _nodes = new Node[64];                   // by id; [0] unused
        private int _nextId = DocumentId;                       // the lowest id never given
        private int[] _free = new int[16];                      // released ids, reused from the next take on
        private int _freeCount;
        private readonly List<Node> _removed = new List<Node>();  // since the last take
        private readonly List<Element> _unresolved = new List<Element>();     // selects whose value asked for names no option yet

        private MutationFeed(Document document) => Document = document;

        /// <summary>
        /// Starts reporting <paramref name="document"/>'s changes, the first records describing its tree as it is: its
        /// nodes created and inserted, their attributes and control state.
        /// </summary>
        /// <exception cref="InvalidOperationException">The document has a feed already.</exception>
        public static MutationFeed Subscribe(Document document)
        {
            ArgumentNullException.ThrowIfNull(document);
            if (document.Feed != null)
                throw new InvalidOperationException("the document's mutations have a subscriber already");
            var feed = new MutationFeed(document);
            feed.Introduce(document);
            document.Feed = feed;
            return feed;
        }

        public Document Document { get; }

        /// <summary>The records not taken yet.</summary>
        public int Pending => _count;

        /// <summary>The nodes that have an id: the document's, and those removed since the last take.</summary>
        public int KnownNodes { get; private set; }

        /// <summary>Whether this is still the document's feed (not disposed).</summary>
        public bool Subscribed => Document.Feed == this;

        /// <summary>The id of <paramref name="node"/>, a node of this feed's document; 0 when the feed does not know it.</summary>
        public int IdOf(Node node) => node != null && (node.Document ?? node) == Document ? node.FeedId : 0;

        /// <summary>The node <paramref name="id"/> names; null for one released or never given.</summary>
        public Node NodeOf(int id) => (uint)id < (uint)_nextId ? _nodes[id] : null;

        /// <summary>
        /// The records since the last take, in the order they replay, ending with the releases of the nodes removed and
        /// not connected again.
        /// </summary>
        /// <remarks>
        /// The span is the feed's own storage: read it before the document changes again. Take at a settled point (a render
        /// batch done): taken between a removal and the insertion that puts the node back, the node is released and sent
        /// again as new.
        /// </remarks>
        public ReadOnlySpan<Mutation> Take()
        {
            ResolveSelects();
            ReleaseRemoved();
            var taken = new ReadOnlySpan<Mutation>(_records, 0, _count);
            _count = 0;
            return taken;
        }

        /// <summary>
        /// Records that build the document as it stands from an empty one, with the ids the feed has given, as the first take
        /// after <see cref="Subscribe"/> does: what a subscriber that joins late starts from (Web-Mirror-Plan.md WM1).
        /// </summary>
        /// <remarks>
        /// The span is the feed's own storage, as <see cref="Take"/>'s is, and the last take's span is no longer valid after
        /// it. Only right after a take, so every known node is in the tree and nothing is pending.
        /// </remarks>
        /// <exception cref="InvalidOperationException">Records are pending: take them first.</exception>
        public ReadOnlySpan<Mutation> Describe()
        {
            if (_count != 0)
                throw new InvalidOperationException("the feed has records not taken: a description comes right after a take");
            Describe(Document);
            var described = new ReadOnlySpan<Mutation>(_records, 0, _count);
            _count = 0;
            return described;
        }

        /// <summary>Stops reporting: the document's nodes lose their ids, records not taken are dropped.</summary>
        public void Dispose()
        {
            if (Document.Feed != this)
                return;
            for (int id = DocumentId; id < _nextId; id++)
            {
                if (_nodes[id] is { } node)
                    node.FeedId = 0;
            }
            Document.Feed = null;
            Array.Clear(_nodes);
            _nextId = DocumentId;
            _count = _freeCount = 0;
            KnownNodes = 0;
            _removed.Clear();
            _unresolved.Clear();
        }

        // ---- the mutation points' calls: each made only for a node with an id ----

        internal void Inserted(ParentNode parent, Node child, Node reference)
        {
            if (child.FeedId == 0)
                Introduce(child);
            Add(new Mutation(MutationKind.Insert, child.FeedId, parent.FeedId, reference?.FeedId ?? 0, 0, null, 0, 0));
        }

        internal void Removed(Node child)
        {
            Add(new Mutation(MutationKind.Remove, child.FeedId, 0, 0, 0, null, 0, 0));
            _removed.Add(child);
        }

        internal void AttributeSet(Element element, int name, string value) => Add(new Mutation(MutationKind.SetAttribute, element.FeedId, 0, 0, name, value, 0, 0));

        internal void AttributeRemoved(Element element, int name) => Add(new Mutation(MutationKind.RemoveAttribute, element.FeedId, 0, 0, name, null, 0, 0));

        internal void TextSet(TextNode text) => Add(new Mutation(MutationKind.SetText, text.FeedId, 0, 0, 0, text.Data, 0, 0));

        internal void ValueSet(Element control, string value) => Add(new Mutation(MutationKind.SetValue, control.FeedId, 0, 0, 0, value, 0, 0));

        /// <summary>A select's value asked for: resolved to an option at the next take if no read resolves it first (Tech-Debt S94).</summary>
        internal void SelectValueSet(Element select, string value)
        {
            ValueSet(select, value);
            if (!_unresolved.Contains(select))
                _unresolved.Add(select);
        }

        internal void CheckedSet(Element control, bool on) => Add(new Mutation(on ? MutationKind.Check : MutationKind.Uncheck, control.FeedId, 0, 0, 0, null, 0, 0));

        internal void SelectionSet(Element control, int anchor, int focus) => Add(new Mutation(MutationKind.Select, control.FeedId, 0, 0, 0, null, anchor, focus));

        internal void OptionChosen(Element select, Element option) => Add(new Mutation(MutationKind.ChooseOption, select.FeedId, 0, option?.FeedId ?? 0, 0, null, 0, 0));

        /// <summary>
        /// A control was made for a known element, or one with a control became known: its state, from now on its own and
        /// not its attributes'. Its options must be known by then.
        /// </summary>
        internal void ControlMade(FormControl control)
        {
            Element element = control.Element;
            if (control.Kind == ControlKind.Select)
            {
                (string requested, Element chosen) = control.Choice;
                if (requested != null)
                    SelectValueSet(element, requested);
                else if (control.HasOption(chosen))
                    OptionChosen(element, chosen);
                return;                                         // else derived from its options, as the replica's will be
            }
            ValueSet(element, control.Value);
            if (control.Kind is ControlKind.Checkbox or ControlKind.Radio)
                CheckedSet(element, control.Checked);
            else if (control.IsText)
                SelectionSet(element, control.Anchor, control.Focus);
        }

        // ---- ids and records ----

        /// <summary>Gives <paramref name="node"/> and the nodes under it without one an id, and reports them made and in place.</summary>
        private void Introduce(Node node)
        {
            int id = NewId(node);
            switch (node)
            {
                case Element element:
                    Add(new Mutation(MutationKind.CreateElement, id, 0, 0, element.Tag, null, 0, 0));
                    for (int i = 0; i < element.AttributeCount; i++)
                        AttributeSet(element, element.AttributeName(i), element.AttributeValue(i));
                    break;
                case TextNode text:
                    Add(new Mutation(MutationKind.CreateText, id, 0, 0, 0, text.Data, 0, 0));
                    return;
                case Comment comment:
                    Add(new Mutation(MutationKind.CreateComment, id, 0, 0, 0, comment.Data, 0, 0));
                    return;
                case DocumentType:
                    // Never rendered, as a comment: the records keep their kinds and a replica its node count.
                    Add(new Mutation(MutationKind.CreateComment, id, 0, 0, 0, string.Empty, 0, 0));
                    return;
            }
            for (Node child = ((ParentNode)node).FirstChild; child != null; child = child.NextSibling)
            {
                // A known child was removed from a known parent before it came here: only its place is news.
                if (child.FeedId == 0)
                    Introduce(child);
                Add(new Mutation(MutationKind.Insert, child.FeedId, id, 0, 0, null, 0, 0));
            }
            if (node is Element { ControlState: { } control })
                ControlMade(control);                           // after the children: a select's choice names one
        }

        /// <summary><see cref="Introduce"/>'s records for a node that has its id, and the nodes under it.</summary>
        private void Describe(Node node)
        {
            int id = node.FeedId;
            switch (node)
            {
                case Element element:
                    Add(new Mutation(MutationKind.CreateElement, id, 0, 0, element.Tag, null, 0, 0));
                    for (int i = 0; i < element.AttributeCount; i++)
                        AttributeSet(element, element.AttributeName(i), element.AttributeValue(i));
                    break;
                case TextNode text:
                    Add(new Mutation(MutationKind.CreateText, id, 0, 0, 0, text.Data, 0, 0));
                    return;
                case Comment comment:
                    Add(new Mutation(MutationKind.CreateComment, id, 0, 0, 0, comment.Data, 0, 0));
                    return;
                case DocumentType:
                    // Never rendered, as a comment: the records keep their kinds and a replica its node count.
                    Add(new Mutation(MutationKind.CreateComment, id, 0, 0, 0, string.Empty, 0, 0));
                    return;
            }
            for (Node child = ((ParentNode)node).FirstChild; child != null; child = child.NextSibling)
            {
                if (child.FeedId == 0)
                    continue;                                   // after a take every node in the tree has one
                Describe(child);
                Add(new Mutation(MutationKind.Insert, child.FeedId, id, 0, 0, null, 0, 0));
            }
            if (node is Element { ControlState: { } control })
                ControlMade(control);
        }

        private int NewId(Node node)
        {
            int id;
            if (_freeCount > 0)
                id = _free[--_freeCount];
            else
            {
                id = _nextId++;
                if (id == _nodes.Length)
                    Array.Resize(ref _nodes, _nodes.Length * 2);
            }
            _nodes[id] = node;
            node.FeedId = id;
            KnownNodes++;
            return id;
        }

        /// <summary>
        /// Each select whose value was asked for and is still unresolved is read, so an option of that value chosen now is
        /// reported in this take: a subscriber applying the records then holds the same option, whenever either side next
        /// reads (Tech-Debt S94). One still without such an option waits for the next take.
        /// </summary>
        private void ResolveSelects()
        {
            int kept = 0;
            for (int i = 0; i < _unresolved.Count; i++)
            {
                Element select = _unresolved[i];
                if (select.FeedId != 0 && select.ControlState is { Kind: ControlKind.Select } control && control.Choice.Requested != null
                    && control.SelectedOption == null)
                    _unresolved[kept++] = select;
            }
            _unresolved.RemoveRange(kept, _unresolved.Count - kept);
        }

        /// <remarks>Only a take releases, so an id released is given again only after the subscriber has read its release.</remarks>
        private void ReleaseRemoved()
        {
            foreach (Node node in _removed)
            {
                if (node.FeedId != 0 && !node.IsConnected)
                    Release(node);
            }
            _removed.Clear();
        }

        private void Release(Node node)
        {
            int id = node.FeedId;
            Add(new Mutation(MutationKind.Release, id, 0, 0, 0, null, 0, 0));
            _nodes[id] = null;
            node.FeedId = 0;
            KnownNodes--;
            if (_freeCount == _free.Length)
                Array.Resize(ref _free, _free.Length * 2);
            _free[_freeCount++] = id;
            if (node is ParentNode parent)
            {
                for (Node child = parent.FirstChild; child != null; child = child.NextSibling)
                {
                    if (child.FeedId != 0)
                        Release(child);
                }
            }
        }

        private void Add(in Mutation record)
        {
            if (_count == _records.Length)
                Array.Resize(ref _records, _records.Length * 2);
            _records[_count++] = record;
        }
    }
}
