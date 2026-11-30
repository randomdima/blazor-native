using System;
using System.Collections.Generic;

namespace BlazorNative.Dom
{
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

        /// <summary>It began with <c>&lt;!DOCTYPE html&gt;</c> (no quirks mode: the engine has none).</summary>
        public bool HasDoctype { get; internal set; }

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
                element.MarkDirty(NodeFlags.StyleDirty);
        }

        internal Action<Element, ElementState> StateObserver { get; set; }

        /// <summary>How many event listeners the document's elements have: dispatch skips the path when there are none.</summary>
        internal int ListenerCount { get; set; }

        /// <summary>
        /// The style rules test an element's siblings or children (<c>:first-child</c>, <c>:nth-child()</c>, <c>:empty</c>,
        /// <c>+</c>, <c>~</c>): inserting or removing a child then restyles the siblings <see cref="SiblingReach"/> says,
        /// and a change of emptiness the parent's siblings. The style engine sets it.
        /// </summary>
        internal bool StructuralSelectors { get; set; }

        /// <summary>How many siblings after and before an inserted or removed element the rules can see change (<c>Selector.SiblingReach</c>); set by the style engine.</summary>
        internal (int After, int Before) SiblingReach { get; set; }

        /// <summary>Scratch for <see cref="Element.Positions"/>: element children counted by tag.</summary>
        internal Dictionary<int, int> TypeCounts => _typeCounts ??= new Dictionary<int, int>();

        private Dictionary<int, int> _typeCounts;

        /// <summary>What an attribute change restyles, from the rules in effect; set by the style engine's passes, null before the first.</summary>
        internal Style.StyleInvalidation StyleInvalidation { get; set; }

        public Element CreateElement(int tag) => new Element(this, tag);

        public Element CreateElement(ReadOnlySpan<char> tag) => new Element(this, Atoms.Intern(tag));

        public TextNode CreateText(string data) => new TextNode(this, data);

        public Comment CreateComment(string data) => new Comment(this, data);
    }
}
