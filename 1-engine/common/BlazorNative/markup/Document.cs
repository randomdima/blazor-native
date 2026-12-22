using System;
using System.Collections.Generic;

namespace BlazorNative.Dom
{
    /// <summary>A document's mode (the Quirks Mode spec, DOM §4.5).</summary>
    public enum DocumentMode : byte
    {
        NoQuirks,
        LimitedQuirks,
        Quirks,
    }

    /// <summary>
    /// A document: its nodes, made through it, and the atom table their names live in (UI-Engine-Plan.md §4.2). The API is
    /// .NET-shaped; U4's authoring layer and U6's script bindings build on it without changing it.
    /// </summary>
    public sealed class Document : ParentNode
    {
        public Document(AtomTable atoms) : base(null) => Atoms = atoms ?? throw new ArgumentNullException(nameof(atoms));

        public AtomTable Atoms { get; }

        /// <summary>Where the document came from, for diagnostics; null for one built in code.</summary>
        public string Source { get; init; }

        /// <summary>It began with <c>&lt;!DOCTYPE html&gt;</c>, or the HTML parser found a doctype.</summary>
        public bool HasDoctype { get; internal set; }

        /// <summary>The document's doctype node (DOM's <c>document.doctype</c>): its first <see cref="DocumentType"/> child; null for none and for the strict parser's.</summary>
        public DocumentType Doctype
        {
            get
            {
                for (Node child = FirstChild; child != null; child = child.NextSibling)
                {
                    if (child is DocumentType doctype)
                        return doctype;
                }
                return null;
            }
        }

        /// <summary>
        /// The document's mode (the Quirks Mode spec), which the HTML parser sets from its doctype; no-quirks for the strict
        /// parser's and for documents built in code. Style and layout do not read it yet (Browser-Requirements.md WR8).
        /// </summary>
        public DocumentMode Mode { get; internal set; }

        /// <summary>
        /// Whether scripting is enabled for the document (HTML §8.1.3.4): the HTML parser sets it with its own; the user
        /// agent sheet then hides <c>noscript</c> (§15.3.1). Read when the document's sheets are made.
        /// </summary>
        public bool Scripting { get; set; }

        /// <summary>The contents of <paramref name="template"/>, as <see cref="Element.TemplateContent"/>; kept for hosts that read them here.</summary>
        public DocumentFragment TemplateContent(Element template) => template.TemplateContent;

        /// <summary>
        /// The document that owns the contents of this document's <c>template</c> elements (HTML §4.12.3, "the appropriate
        /// template contents owner document"): made on first use, with no browsing context and never rendered, sharing this
        /// document's atoms; its own owner is itself.
        /// </summary>
        /// <remarks>
        /// Contents belong to it so that nothing in them is the main document's: a host's custom elements are not upgraded
        /// there, scripts do not run, images do not load. Cloning or adopting them into this document is what makes them its.
        /// </remarks>
        public Document TemplateContentsOwner
        {
            get
            {
                if (_templateContentsOwner == null)
                {
                    _templateContentsOwner = new Document(Atoms) { Source = Source, IsTemplateContentsOwner = true };
                    _templateContentsOwner._templateContentsOwner = _templateContentsOwner;
                }
                return _templateContentsOwner;
            }
        }

        private Document _templateContentsOwner;

        /// <summary>Whether this is another document's <see cref="TemplateContentsOwner"/>: inert, with no browsing context.</summary>
        public bool IsTemplateContentsOwner { get; private init; }

        /// <summary>The root element: the document's one element child.</summary>
        public Element DocumentElement => FirstElementChild;

        /// <summary>The first element in document order whose id is <paramref name="id"/>, or null.</summary>
        public Element GetElementById(string id)
        {
            int atom = Atoms.Find(id);
            return atom == AtomTable.None || DocumentElement == null ? null : Find(DocumentElement, atom);

            static Element Find(Element element, int atom)
            {
                if (element.Id == atom)
                    return element;
                for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                {
                    if (Find(child, atom) is { } found)
                        return found;
                }
                return null;
            }
        }

        /// <summary>
        /// Tells the style engine that an element's state changed, so what selectors on that state match is restyled
        /// (StyleEngine.StateChanged); without a view, the element alone is restyled.
        /// </summary>
        internal void StateChanged(Element element, ElementState changed)
        {
            if (StateObserver != null)
                StateObserver(element, changed);
            else
            {
                element.MarkDirty(NodeFlags.StyleDirty);
                element.HasMayChange();
            }
        }

        internal Action<Element, ElementState> StateObserver { get; set; }

        /// <summary>The feed reporting the document's changes; null while none is subscribed (<see cref="MutationFeed.Subscribe"/>).</summary>
        internal MutationFeed Feed { get; set; }

        /// <summary>
        /// The elements with one of <see cref="Element.TransientStates"/>, kept by <see cref="Element.SetState"/>: the
        /// candidates of a <c>~</c> whose left compound needs one (Performance-Plan.md P20), instead of every earlier sibling.
        /// </summary>
        /// <remarks>
        /// Removing an element clears none of its states, so one removed while hovered or focused stays listed. Past a bound,
        /// those no longer connected are dropped and lose their transient states (<see cref="ForgetDisconnected"/>), as
        /// interaction forgets them once removed; an element removed and inserted again in between keeps them.
        /// </remarks>
        internal List<Element> InTransientState { get; } = new List<Element>();

        private int _forgetDisconnectedAt = 64;

        /// <summary>Whether a <c>~</c> whose left compound needs a transient state looks its candidates up in <see cref="InTransientState"/>; set by the style engine.</summary>
        internal bool SiblingsByState { get; set; } = true;

        internal void TransientStateEntered(Element element)
        {
            if (InTransientState.Count >= _forgetDisconnectedAt)
                ForgetDisconnected();
            InTransientState.Add(element);
        }

        internal void TransientStateLeft(Element element) => InTransientState.Remove(element);

        private void ForgetDisconnected()
        {
            List<Element> listed = InTransientState;
            int kept = 0;
            for (int i = 0; i < listed.Count; i++)
            {
                if (listed[i].IsConnected)
                    listed[kept++] = listed[i];
                else
                    listed[i].ForgetTransientStates();
            }
            listed.RemoveRange(kept, listed.Count - kept);
            _forgetDisconnectedAt = Math.Max(64, 2 * kept);
        }

        /// <summary>
        /// Bumped by every change of a child list or an attribute of the document's nodes: a host's live collections over
        /// the tree (a browser's <c>getElementsByTagName</c>) are valid while it is what they read.
        /// </summary>
        public int TreeVersion { get; internal set; }

        /// <summary>
        /// Bumped when a <c>style</c> or <c>link</c> element enters or leaves the document's tree: <see cref="DocumentSheets"/>
        /// looks for its sheet elements again only then.
        /// </summary>
        internal int SheetElementsVersion { get; set; }

        /// <summary>Called with each <c>link</c> element that enters the document's tree (<see cref="DocumentLoader.PrepareSheets"/>).</summary>
        internal Action<Element> LinkConnected { get; set; }

        /// <summary>Whether an element of the document ever had a shadow root attached: dirty marks and style walk the flat tree from then on.</summary>
        public bool HasShadowRoots { get; internal set; }

        /// <summary>The host's dispatch of the document's events (<see cref="IDocumentEventHost"/>); null for none, as in apps.</summary>
        public IDocumentEventHost EventHost { get; set; }

        /// <summary>How many event listeners the document's elements have: dispatch skips the path when there are none.</summary>
        internal int ListenerCount { get; set; }

        /// <summary>
        /// The style rules test an element's siblings or children (<c>:first-child</c>, <c>:nth-child()</c>, <c>:empty</c>,
        /// <c>+</c>, <c>~</c>): inserting or removing a child then restyles the siblings <see cref="SiblingReaches"/> says,
        /// and a change of emptiness the parent's siblings. The style engine sets it.
        /// </summary>
        internal bool StructuralSelectors { get; set; }

        /// <summary>Whether the rules use <c>:has()</c>, and one with a sibling combinator (Web-Pages-Plan.md WE17): a change restyles the ancestors, and the earlier siblings.</summary>
        internal bool HasSelectors { get; set; }
        internal bool HasSiblingSelectors { get; set; }

        /// <summary>Which siblings of an inserted or removed element the rules can see change; set by the style engine.</summary>
        internal Style.SiblingReaches SiblingReaches { get; set; } = Style.SiblingReaches.None;

        /// <summary>
        /// The element inserted last since the style engine's last pass, whose insertion marked the siblings after it that
        /// the rules reach: an insertion just before it need not mark those again (<c>DomRenderer</c> attaches a run of new
        /// rows last first, each before the one attached just before it). Cleared by each pass.
        /// </summary>
        internal Element LastInserted { get; set; }

        /// <summary>
        /// Elements whose children an insertion or removal reached further than it marked one by one: before its next pass,
        /// the style engine restyles each child a key of <see cref="SiblingReaches"/> reaches far (<see cref="Element.SiblingsToCheck"/>).
        /// </summary>
        internal List<Element> SiblingsToCheck { get; } = new List<Element>();

        /// <summary>What the style pass in progress found scanning children for sibling combinators and <c>of S</c>; inactive outside one.</summary>
        internal Css.SiblingScans SiblingScans { get; } = new Css.SiblingScans();

        /// <summary>Scratch for <see cref="Element.Positions"/>: element children counted by tag.</summary>
        internal Dictionary<int, int> TypeCounts => _typeCounts ??= new Dictionary<int, int>();

        private Dictionary<int, int> _typeCounts;

        /// <summary>What an attribute change restyles, from the rules in effect; set by the style engine's passes, null before the first.</summary>
        internal Style.StyleInvalidation StyleInvalidation { get; set; }

        public Element CreateElement(int tag) => new Element(this, tag);

        public Element CreateElement(ReadOnlySpan<char> tag) => new Element(this, Atoms.Intern(tag));

        /// <summary>An element in <paramref name="ns"/>, its local name <paramref name="tag"/> as given (SVG's names keep their case).</summary>
        public Element CreateElement(ReadOnlySpan<char> tag, ElementNamespace ns) => new Element(this, Atoms.Intern(tag)) { Namespace = ns };

        public TextNode CreateText(string data) => new TextNode(this, data);

        public Comment CreateComment(string data) => new Comment(this, data);

        public DocumentType CreateDocumentType(string name, string publicId, string systemId) => new DocumentType(this, name, publicId, systemId);

        public DocumentFragment CreateDocumentFragment() => new DocumentFragment(this);

        /// <summary>
        /// Adopts <paramref name="node"/> and the nodes under it (DOM §4.5 "adopt"): removed from its parent, then made this
        /// document's. Between documents with different atom tables the names are interned again here; an element's
        /// listeners move their count, and its interaction states are forgotten, as for a removed element.
        /// </summary>
        public void Adopt(Node node)
        {
            ArgumentNullException.ThrowIfNull(node);
            if (node is Document)
                throw new ArgumentException("a document cannot be adopted", nameof(node));
            node.Parent?.RemoveChild(node);
            Document old = node.Document;
            if (old == this)
                return;
            AdoptTree(node, old);
        }

        private void AdoptTree(Node node, Document old)
        {
            node.Document = this;
            node.FeedId = 0;
            if (node is Element element)
            {
                element.Adopted(old, this);
                // HTML §4.12.3's adopting steps: a template's contents follow it into the new document's owner of contents.
                if (element.TemplateContentIfMade is { } content && content.Document != TemplateContentsOwner)
                    TemplateContentsOwner.AdoptTree(content, content.Document);
            }
            if (node is ParentNode parent)
            {
                for (Node child = parent.FirstChild; child != null; child = child.NextSibling)
                    AdoptTree(child, old);
            }
        }
    }
}
