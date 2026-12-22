using System;
using System.Collections.Generic;

namespace BlazorNative.Dom
{
    /// <summary>
    /// What a frame must redo for a node (UI-Engine-Plan.md §3.3). Mutations set them; style, layout and paint clear them
    /// as they run. The "Child" flags mark the path from the root down to dirty nodes, so a frame skips clean subtrees.
    /// </summary>
    [Flags]
    public enum NodeFlags : ushort
    {
        None = 0,

        /// <summary>The node and everything under it restyle.</summary>
        StyleDirty = 1,
        ChildStyleDirty = 2,
        LayoutDirty = 4,
        ChildLayoutDirty = 8,
        PaintDirty = 16,
        ChildPaintDirty = 32,

        /// <summary>
        /// The node restyles; its children only where what they take from it changed (Performance-Plan.md P3): its
        /// inherited values, custom properties or flex-ness, or a non-inherited value a child takes with <c>inherit</c>.
        /// </summary>
        SelfStyleDirty = 64,

        /// <summary>
        /// The element's transform alone changed, and it waits in <c>StyleEngine.TransformsChanged</c> for its matrix to be
        /// rewritten in place (Performance-Plan.md P18): not a stage's flag, so not in <see cref="AnyDirty"/>.
        /// </summary>
        TransformChanged = 128,

        /// <summary>
        /// Beside <see cref="SelfStyleDirty"/>: the element is dirty for its style attribute alone, which no selector tests,
        /// so it and its pseudo-elements match what they matched at its last restyle (Tech-Debt S80). Set only by
        /// <c>StyleInvalidation.AttributeChanged</c>; any other style mark clears it (<see cref="Node.MarkDirty"/>).
        /// </summary>
        StyleAttributeOnly = 256,

        /// <summary>Every flag that asks a stage to run.</summary>
        AnyDirty = StyleDirty | SelfStyleDirty | ChildStyleDirty | LayoutDirty | ChildLayoutDirty | PaintDirty | ChildPaintDirty,
    }

    /// <summary>
    /// A node of a document: element, text, comment, doctype, document fragment, or the document itself
    /// (UI-Engine-Plan.md §4.2, DOM §4.4).
    /// </summary>
    public abstract class Node
    {
        private protected Node(Document document) => Document = document;

        /// <summary>The node's document (DOM's node document): the one that made it, or adopted it since; null for the document itself.</summary>
        public Document Document { get; internal set; }

        /// <summary>
        /// The host's object for the node (Browser-Requirements.md WR41): a browser's script wrapper, set the first time
        /// script sees the node. The engine never reads it, and it does not move with an adopted node's other state.
        /// </summary>
        public object HostData;

        public ParentNode Parent { get; internal set; }
        public Node PreviousSibling { get; internal set; }
        public Node NextSibling { get; internal set; }
        public NodeFlags Flags { get; internal set; }

        /// <summary>The node's id in its document's <see cref="MutationFeed"/>; 0 when the feed is off or does not know it.</summary>
        /// <remarks>The mutation points test it, and only it, before reporting: one branch when the feed is off.</remarks>
        internal int FeedId;

        /// <summary>Whether a document holds the node, as the DOM's <c>isConnected</c>.</summary>
        public bool IsConnected
        {
            get
            {
                Node node = this;
                while (true)
                {
                    if (node.Parent != null)
                        node = node.Parent;
                    else if (node is ShadowRoot root)
                        node = root.Host;          // the shadow-including root (DOM §4.8)
                    else
                        return node is Document;
                }
            }
        }

        /// <summary>The nearest preceding sibling that is an element: what structural selectors (`:first-child`, `+`) look at.</summary>
        public Element PreviousElementSibling
        {
            get
            {
                Node node = PreviousSibling;
                while (node != null && node is not Element)
                    node = node.PreviousSibling;
                return (Element)node;
            }
        }

        public Element NextElementSibling
        {
            get
            {
                Node node = NextSibling;
                while (node != null && node is not Element)
                    node = node.NextSibling;
                return (Element)node;
            }
        }

        /// <summary>Sets <paramref name="flags"/> here and the matching "Child" flags on every ancestor up to one that has them already.</summary>
        internal void MarkDirty(NodeFlags flags)
        {
            if ((flags & (NodeFlags.StyleDirty | NodeFlags.SelfStyleDirty)) != 0)
                Flags &= ~NodeFlags.StyleAttributeOnly;
            Flags |= flags;
            NodeFlags up = ((flags & (NodeFlags.StyleDirty | NodeFlags.SelfStyleDirty | NodeFlags.ChildStyleDirty)) != 0 ? NodeFlags.ChildStyleDirty : 0)
                           | ((flags & (NodeFlags.LayoutDirty | NodeFlags.ChildLayoutDirty)) != 0 ? NodeFlags.ChildLayoutDirty : 0)
                           | ((flags & (NodeFlags.PaintDirty | NodeFlags.ChildPaintDirty)) != 0 ? NodeFlags.ChildPaintDirty : 0);
            // Through the flat tree once a shadow root exists (Web-Pages-Plan.md WE7): style and layout walk it.
            if ((this as Document ?? Document)?.HasShadowRoots == true)
            {
                for (ParentNode parent = FlatTree.FlatParent(this); parent != null && (parent.Flags & up) != up; parent = FlatTree.FlatParent(parent))
                    parent.Flags |= up;
                return;
            }
            for (ParentNode parent = Parent; parent != null && (parent.Flags & up) != up; parent = parent.Parent)
                parent.Flags |= up;
        }
    }

    /// <summary>A node with children: an element or the document.</summary>
    public abstract class ParentNode : Node
    {
        private protected ParentNode(Document document) : base(document)
        {
        }

        /// <summary>Clears <paramref name="flags"/> on this node and every descendant: a stage that ran over the whole tree.</summary>
        internal void ClearFlags(NodeFlags flags)
        {
            Flags &= ~flags;
            if (this is Element { ShadowRoot: { } shadow })
                shadow.ClearFlags(flags);
            for (Node child = FirstChild; child != null; child = child.NextSibling)
            {
                if (child is ParentNode parent)
                    parent.ClearFlags(flags);
                else
                    child.Flags &= ~flags;
            }
        }

        /// <summary>
        /// Clears <paramref name="flags"/> on the nodes <see cref="Node.MarkDirty"/> set them on, following <paramref name="childFlag"/>
        /// down from this node: a stage that ran over what was marked.
        /// </summary>
        /// <remarks>Not after a parse's appends, which mark nodes without the path (<see cref="AppendParsed"/>).</remarks>
        internal void ClearMarked(NodeFlags flags, NodeFlags childFlag)
        {
            bool children = (Flags & childFlag) != 0;
            Flags &= ~(flags | childFlag);
            if (!children)
                return;
            for (Node child = FirstChild; child != null; child = child.NextSibling)
            {
                if ((child.Flags & (flags | childFlag)) == 0)
                    continue;
                if (child is ParentNode parent)
                    parent.ClearMarked(flags, childFlag);
                else
                    child.Flags &= ~(flags | childFlag);
            }
        }

        public Node FirstChild { get; private set; }
        public Node LastChild { get; private set; }

        /// <summary>
        /// Counts the links and unlinks of children: the children's <see cref="Element.Positions"/> are valid while it is
        /// <see cref="NumberedVersion"/>, and a host's live list of them (a browser's <c>childNodes</c>) while it is what it read.
        /// </summary>
        public int ChildrenVersion { get; private set; }

        /// <summary>The <see cref="ChildrenVersion"/> the element children were last numbered at; 0, never, which no parent with children has.</summary>
        internal int NumberedVersion;

        private void ChildrenChanged()
        {
            ChildrenVersion = ChildrenVersion == int.MaxValue ? 1 : ChildrenVersion + 1;
            OwnerDocument.TreeVersion++;
        }

        public Element FirstElementChild => FirstChild as Element ?? FirstChild?.NextElementSibling;

        public void AppendChild(Node child) => InsertBefore(child, null);

        /// <summary>Inserts <paramref name="child"/> before <paramref name="reference"/> (a child of this node; null: at the end), moving it from wherever it was.</summary>
        /// <remarks>
        /// As DOM's insert (§4.2.3): a <see cref="DocumentFragment"/>'s children are inserted in its place, in order, and a
        /// node of another document is adopted first (<see cref="Document.Adopt"/>). The DOM's other validity checks
        /// (a doctype only under the document, one root element) are the caller's.
        /// </remarks>
        public void InsertBefore(Node child, Node reference)
        {
            ArgumentNullException.ThrowIfNull(child);
            if (reference != null && reference.Parent != this)
                throw new ArgumentException("not a child of this node", nameof(reference));
            if (child is Document)
                throw new ArgumentException("a document cannot be inserted", nameof(child));
            if (child is DocumentFragment fragment)
            {
                if (fragment.Document != OwnerDocument)
                    OwnerDocument.Adopt(fragment);
                for (ParentNode ancestor = this; ancestor != null; ancestor = HostIncludingParent(ancestor))
                {
                    if (ancestor == fragment)
                        throw new ArgumentException("a node cannot be inserted into itself", nameof(child));
                }
                while (fragment.FirstChild is { } moved)
                    InsertBefore(moved, reference);
                return;
            }
            if (child.Document != OwnerDocument)
                OwnerDocument.Adopt(child);
            for (ParentNode ancestor = this; ancestor != null; ancestor = HostIncludingParent(ancestor))
            {
                if (ancestor == child)
                    throw new ArgumentException("a node cannot be inserted into itself", nameof(child));
            }
            if (child == reference)
                return;
            ParentNode previousParent = child.Parent;
            if (previousParent != null)
                previousParent.RemoveChild(child);
            bool empty = IsEmpty;
            child.Parent = this;
            child.NextSibling = reference;
            child.PreviousSibling = reference != null ? reference.PreviousSibling : LastChild;
            if (child.PreviousSibling != null)
                child.PreviousSibling.NextSibling = child;
            else
                FirstChild = child;
            if (reference != null)
                reference.PreviousSibling = child;
            else
                LastChild = child;
            ChildrenChanged();
            SheetElementsMayChange(child, inserted: true);
            (child as Element)?.HasMayChange();
            if (OwnerDocument.HasShadowRoots)
                ShadowAssignmentsMayChange(child);
            // The new node is styled from scratch; this node's boxes change, or inside an svg its scene's nodes (SVG-Plan.md SV2);
            // its siblings may match structural selectors differently.
            bool inSvg = Images.SvgScene.StructureChanged(this);
            child.MarkDirty(inSvg ? NodeFlags.StyleDirty | NodeFlags.PaintDirty : NodeFlags.StyleDirty | NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            MarkDirty(inSvg ? NodeFlags.PaintDirty : NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            if (TestsSiblingsOf(child))
            {
                SiblingsChanged(child.NextElementSibling, child.PreviousElementSibling);
                OwnerDocument.LastInserted = (Element)child;
            }
            EmptinessChanged(empty);
            if (FeedId != 0)
                OwnerDocument.Feed.Inserted(this, child, reference);
        }

        /// <summary>A node's parent, or for a template's contents the template (DOM's host-including inclusive ancestors).</summary>
        private static ParentNode HostIncludingParent(ParentNode node) => node.Parent ?? (node as DocumentFragment)?.TemplateHost;

        /// <summary>Whether inserting or removing <paramref name="child"/> can change how its siblings match: selectors test siblings, and it is an element's element.</summary>
        private bool TestsSiblingsOf(Node child) => child is Element && this is Element && OwnerDocument.StructuralSelectors;

        /// <summary>Siblings marked one by one before an insertion or removal restyles the whole parent instead.</summary>
        private const int SiblingsMarked = 16;

        /// <summary>
        /// A child element was inserted or removed (or changed whether it is <c>:empty</c>) between <paramref name="after"/>
        /// and <paramref name="before"/>, the element siblings now after and before the place (Performance-Plan.md P10):
        /// restyles those the rules can see change, each with its subtree, as far after and before the place as
        /// <see cref="Document.SiblingReaches"/> says for what each can match (Tech-Debt S58). Within
        /// <see cref="SiblingsMarked"/> of the place they are marked here. Further, a reach that any sibling has, or narrow
        /// invalidation off, restyles this element's subtree instead, and later insertions and removals here mark nothing
        /// until it has: inserting n rows at the start of a list with <c>:nth-child()</c> marks 16 siblings once, not n²/2.
        /// A reach that only keyed siblings have lists this element for the style engine, which restyles its children with
        /// such a key once before its next pass, so a long list none of whose items can match costs one walk a pass.
        /// The siblings after <see cref="Document.LastInserted"/> were marked by its own insertion.
        /// </summary>
        private void SiblingsChanged(Element after, Element before)
        {
            if ((Flags & NodeFlags.StyleDirty) != 0)
                return;
            Document document = OwnerDocument;
            if (after == document.LastInserted)
                after = null;
            if (document.StyleInvalidation is { Narrow: false } || !MarkSiblings(after, true) || !MarkSiblings(before, false))
                MarkDirty(NodeFlags.StyleDirty);
        }

        /// <summary>
        /// Marks the siblings from <paramref name="from"/> on that the rules reach, up to <see cref="SiblingsMarked"/> of
        /// them; past that, lists this element when only keyed siblings are in reach, and returns false when any are.
        /// </summary>
        private bool MarkSiblings(Element from, bool forward)
        {
            Style.SiblingReaches reaches = OwnerDocument.SiblingReaches;
            int any = forward ? reaches.AnyAfter : reaches.AnyBefore, reach = Math.Max(any, forward ? reaches.KeyedAfter : reaches.KeyedBefore);
            int distance = 0;
            for (Element sibling = from; sibling != null && distance < reach; sibling = forward ? sibling.NextElementSibling : sibling.PreviousElementSibling)
            {
                if (++distance > SiblingsMarked)
                {
                    if (any >= distance)
                        return false;
                    CheckSiblingsLater(forward ? (byte)1 : (byte)2);
                    return true;
                }
                if (reaches.Reaches(sibling, distance, forward))
                    sibling.MarkDirty(NodeFlags.StyleDirty);
            }
            return true;
        }

        private void CheckSiblingsLater(byte side)
        {
            var element = (Element)this;
            if (element.SiblingsToCheck == 0)
                OwnerDocument.SiblingsToCheck.Add(element);
            element.SiblingsToCheck |= side;
        }

        /// <summary>
        /// Restyles the children of the elements <see cref="CheckSiblingsLater"/> listed that a key reaches past
        /// <see cref="SiblingsMarked"/>; the style engine's, before a pass.
        /// </summary>
        internal static void CheckListedSiblings(Document document)
        {
            List<Element> listed = document.SiblingsToCheck;
            Style.SiblingReaches reaches = document.SiblingReaches;
            foreach (Element parent in listed)
            {
                byte sides = parent.SiblingsToCheck;
                parent.SiblingsToCheck = 0;
                if ((parent.Flags & NodeFlags.StyleDirty) != 0)
                    continue;
                for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
                {
                    if (reaches.ReachesBeyond(child, SiblingsMarked, after: (sides & 1) != 0, before: (sides & 2) != 0))
                        child.MarkDirty(NodeFlags.StyleDirty);
                }
            }
            listed.Clear();
        }

        /// <summary>Whether <c>:empty</c> matches: no element child and no text.</summary>
        internal bool IsEmpty
        {
            get
            {
                for (Node child = FirstChild; child != null; child = child.NextSibling)
                {
                    if (child is Element || (child is TextNode text && text.Data.Length > 0))
                        return false;
                }
                return true;
            }
        }

        /// <summary>
        /// <c>:empty</c> may now match this element differently than when it was <paramref name="wasEmpty"/>: when selectors
        /// test structure, this element restyles, and the siblings that a sibling combinator or <c>:nth-child(… of :empty)</c>
        /// relates to it, as for an insertion in its place.
        /// </summary>
        internal void EmptinessChanged(bool wasEmpty)
        {
            if (this is not Element || !OwnerDocument.StructuralSelectors || IsEmpty == wasEmpty)
                return;
            MarkDirty(NodeFlags.StyleDirty);
            if (Parent is Element parent)
                parent.SiblingsChanged(NextElementSibling, PreviousElementSibling);
        }

        /// <summary>The parser's append: a new node at the end, everything about it still to do; no checks, no walk up the tree.</summary>
        /// <remarks>A new document is dirty throughout (§3.3), so each node is marked as it is made and the walk that <see cref="InsertBefore"/> does is not needed.</remarks>
        internal void AppendParsed(Node child)
        {
            child.Parent = this;
            child.PreviousSibling = LastChild;
            if (LastChild != null)
                LastChild.NextSibling = child;
            else
                FirstChild = child;
            LastChild = child;
            ChildrenChanged();
            if (child is Element { Tag: KnownAtoms.Style or KnownAtoms.Link } sheet)
            {
                OwnerDocument.SheetElementsVersion++;
                if (sheet.Tag == KnownAtoms.Link)
                    OwnerDocument.LinkConnected?.Invoke(sheet);
            }
            child.Flags = NodeFlags.StyleDirty | NodeFlags.LayoutDirty | NodeFlags.PaintDirty;
            Flags |= NodeFlags.ChildStyleDirty | NodeFlags.ChildLayoutDirty;
        }

        public void RemoveChild(Node child)
        {
            ArgumentNullException.ThrowIfNull(child);
            if (child.Parent != this)
                throw new ArgumentException("not a child of this node", nameof(child));
            bool wasEmpty = IsEmpty;
            bool siblings = TestsSiblingsOf(child);
            (Element after, Element before) = siblings ? (child.NextElementSibling, child.PreviousElementSibling) : (null, null);
            Element slot = OwnerDocument.HasShadowRoots ? FlatTree.SlotOf(child) : null;
            SheetElementsMayChange(child);
            (child as Element)?.HasMayChange();
            Unlink(child);
            if (OwnerDocument.HasShadowRoots)
            {
                slot?.MarkDirty(NodeFlags.StyleDirty | NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                ShadowAssignmentsMayChange(child);
            }
            MarkDirty(Images.SvgScene.StructureChanged(this) ? NodeFlags.PaintDirty : NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            if (siblings)
                SiblingsChanged(after, before);
            EmptinessChanged(wasEmpty);
            if (FeedId != 0)
                OwnerDocument.Feed.Removed(child);
        }

        private void Unlink(Node child)
        {
            if (child.PreviousSibling != null)
                child.PreviousSibling.NextSibling = child.NextSibling;
            else
                FirstChild = child.NextSibling;
            if (child.NextSibling != null)
                child.NextSibling.PreviousSibling = child.PreviousSibling;
            else
                LastChild = child.PreviousSibling;
            child.Parent = null;
            child.PreviousSibling = null;
            child.NextSibling = null;
            ChildrenChanged();
        }

        private Document OwnerDocument => this as Document ?? Document;

        /// <summary>
        /// Counts a change of the document's sheet elements (<see cref="Document.SheetElementsVersion"/>) when
        /// <paramref name="child"/>, linked into or out of the document's own tree (not a shadow tree's or a detached one's),
        /// is or holds a <c>style</c> or <c>link</c> element.
        /// </summary>
        /// <remarks>An inserted <c>link</c> is told to <see cref="Document.LinkConnected"/>.</remarks>
        private void SheetElementsMayChange(Node child, bool inserted = false)
        {
            if (child is not Element element || !InDocumentTree())
                return;
            bool counted = false;
            Action<Element> linkConnected = inserted ? OwnerDocument.LinkConnected : null;
            for (Node node = element; node != null; node = FlatTree.NextInShadow(node, element))
            {
                if (node is Element { Tag: KnownAtoms.Style or KnownAtoms.Link } sheet)
                {
                    if (!counted)
                        OwnerDocument.SheetElementsVersion++;
                    counted = true;
                    if (linkConnected == null)
                        return;
                    if (sheet.Tag == KnownAtoms.Link)
                        linkConnected(sheet);
                }
            }
        }

        private bool InDocumentTree()
        {
            ParentNode root = this;
            while (root.Parent != null)
                root = root.Parent;
            return root is Document;
        }

        /// <summary>
        /// A child inserted or removed where shadow trees are (Web-Pages-Plan.md WE7): under a host, or a subtree with a slot
        /// in a shadow tree, the slots' assignments may change, so the shadow tree's slots are restyled and laid out.
        /// </summary>
        private void ShadowAssignmentsMayChange(Node child)
        {
            if (this is Element { ShadowRoot: { } shadow })
                FlatTree.AssignmentsChanged(shadow);
            else if (FlatTree.RootOf(this) is ShadowRoot root && FlatTree.HasSlot(child))
                FlatTree.AssignmentsChanged(root);
        }
    }

    /// <summary>A run of text; its characters as the source gave them, references decoded and line breaks normalised.</summary>
    public sealed class TextNode : Node
    {
        private string _data;

        internal TextNode(Document document, string data) : base(document) => _data = data ?? string.Empty;

        public string Data
        {
            get => _data;
            set
            {
                bool flips = (_data.Length == 0) != string.IsNullOrEmpty(value);
                bool parentWasEmpty = flips && Parent != null && Parent.IsEmpty;
                _data = value ?? string.Empty;
                if (Images.SvgScene.TextChanged(Parent))
                    MarkDirty(NodeFlags.PaintDirty);            // inside an svg: its scene's text, no CSS box (SVG-Plan.md SV6)
                else
                {
                    MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                    Parent?.MarkDirty(NodeFlags.LayoutDirty);
                }
                if (flips)
                    Parent?.EmptinessChanged(parentWasEmpty);
                if (FeedId != 0)
                    Document.Feed.TextSet(this);
            }
        }
    }

    /// <summary>A comment, kept so a document round-trips; it never renders, so a change of its data is not reported to the feed.</summary>
    public sealed class Comment : Node
    {
        private string _data;

        internal Comment(Document document, string data) : base(document) => _data = data ?? string.Empty;

        public string Data
        {
            get => _data;
            set => _data = value ?? string.Empty;
        }
    }

    /// <summary>
    /// A doctype (DOM §4.6): a child of the document only, before its root element; it never renders. The identifiers are
    /// null when the doctype had none (the DOM's are then empty), as html5lib-tests tell the two apart.
    /// </summary>
    public sealed class DocumentType : Node
    {
        internal DocumentType(Document document, string name, string publicId, string systemId) : base(document)
            => (Name, PublicId, SystemId) = (name ?? string.Empty, publicId, systemId);

        public string Name { get; }
        public string PublicId { get; }
        public string SystemId { get; }
    }

    /// <summary>
    /// A document fragment (DOM §4.7): a parent with no parent of its own; inserting it inserts its children instead
    /// (<see cref="ParentNode.InsertBefore"/>). Never styled or laid out.
    /// </summary>
    public class DocumentFragment : ParentNode
    {
        internal DocumentFragment(Document document) : base(document)
        {
        }

        /// <summary>The <c>template</c> element whose contents this is (DOM's host of a template's contents); null for any other fragment.</summary>
        public Element TemplateHost { get; internal init; }
    }
}
