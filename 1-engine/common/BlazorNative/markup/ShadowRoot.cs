using System;
using System.Collections.Generic;
using BlazorNative.Css;

namespace BlazorNative.Dom
{
    /// <summary>A shadow root's mode (DOM §4.8): whether script outside reaches it through its host.</summary>
    public enum ShadowRootMode : byte { Open, Closed }

    /// <summary>
    /// A shadow root (DOM §4.8; Web-Pages-Plan.md WE7): a fragment attached to its <see cref="Host"/>, whose children the
    /// host renders in place of its own; the host's children render where a <c>slot</c> of the shadow tree assigns them
    /// (<see cref="FlatTree"/>). Its <see cref="StyleSheets"/>, given by the host application (the <c>style</c> elements in
    /// it and its adopted sheets), style its tree alone, with <c>:host</c> and <c>::slotted()</c> reaching out of it.
    /// </summary>
    public sealed class ShadowRoot : DocumentFragment
    {
        private IReadOnlyList<CssStyleSheet> _sheets = [];
        private Dictionary<Node, Element> _assignments;
        private int _assignedAt = -1;

        internal ShadowRoot(Element host, ShadowRootMode mode) : base(host.Document) => (Host, Mode) = (host, mode);

        public Element Host { get; }

        public ShadowRootMode Mode { get; }

        /// <summary>The sheets that style the shadow tree, in cascade order; setting them restyles the host and its trees.</summary>
        public IReadOnlyList<CssStyleSheet> StyleSheets
        {
            get => _sheets;
            set
            {
                _sheets = value ?? [];
                SheetsVersion++;
                Host.MarkDirty(NodeFlags.StyleDirty | NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                FlatTree.MarkSubtree(Host);
            }
        }

        /// <summary>Changes with <see cref="StyleSheets"/>: what the style engine keys the tree's rules on.</summary>
        public int SheetsVersion { get; private set; }

        /// <summary>
        /// The slot a child of the host is assigned to (DOM §4.2.2.4, named slot assignment): the first <c>slot</c> in tree
        /// order whose <c>name</c> is the child's <c>slot</c> (an element's; a text node's is empty); null for none.
        /// </summary>
        public Element SlotOf(Node child)
        {
            Assign();
            return _assignments.TryGetValue(child, out Element slot) ? slot : null;
        }

        /// <summary>The host's children assigned to <paramref name="slot"/>, in tree order, into <paramref name="into"/>.</summary>
        public void AssignedNodes(Element slot, List<Node> into)
        {
            Assign();
            for (Node child = Host.FirstChild; child != null; child = child.NextSibling)
            {
                if (_assignments.TryGetValue(child, out Element s) && s == slot)
                    into.Add(child);
            }
        }

        /// <summary>The assignment, worked out again after any change of the document's tree (the tree version moves).</summary>
        private void Assign()
        {
            int version = Document.TreeVersion;
            if (_assignments != null && _assignedAt == version)
                return;
            _assignments ??= new Dictionary<Node, Element>();
            _assignments.Clear();
            _assignedAt = version;
            int slotAtom = Document.Atoms.Intern("slot"), nameAtom = Document.Atoms.Intern("name");
            var slots = new List<(string Name, Element Slot)>();
            for (Node n = FirstChild; n != null; n = FlatTree.NextInShadow(n, this))
            {
                if (n is Element { Namespace: ElementNamespace.Html } e && e.Tag == slotAtom)
                {
                    string name = e.GetAttribute(nameAtom) ?? "";
                    if (!slots.Exists(s => s.Name == name))
                        slots.Add((name, e));
                }
            }
            if (slots.Count == 0)
                return;
            for (Node child = Host.FirstChild; child != null; child = child.NextSibling)
            {
                string name = child switch
                {
                    Element e => e.GetAttribute(slotAtom) ?? "",
                    TextNode => "",
                    _ => null,
                };
                if (name == null)
                    continue;
                foreach ((string slotName, Element slot) in slots)
                {
                    if (slotName == name)
                    {
                        _assignments[child] = slot;
                        break;
                    }
                }
            }
        }
    }

    public sealed partial class Element
    {
        /// <summary>The element's shadow root; null for none (the closed one's too, to the host application it is still here).</summary>
        public ShadowRoot ShadowRoot { get; private set; }

        /// <summary>
        /// Attaches a shadow root (DOM §4.8, <c>attachShadow</c>'s engine part; the element and namespace checks are the
        /// caller's): from now on the element renders its shadow tree, and its children where slots assign them.
        /// </summary>
        public ShadowRoot AttachShadow(ShadowRootMode mode)
        {
            if (ShadowRoot != null)
                throw new InvalidOperationException("the element has a shadow root already");
            ShadowRoot = new ShadowRoot(this, mode);
            Document.HasShadowRoots = true;
            Document.TreeVersion++;
            MarkDirty(NodeFlags.StyleDirty | NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            return ShadowRoot;
        }

        private byte _defined;

        /// <summary>
        /// Whether <c>:defined</c> matches (HTML §4.16.3): by default, unless the element is an HTML element whose name has a
        /// hyphen (a custom element waiting for its definition); the host application sets it once it upgrades the element.
        /// Setting it restyles the element's subtree.
        /// </summary>
        public bool IsDefined
        {
            get => _defined == 0 ? Namespace != ElementNamespace.Html || !Document.Atoms.Name(Tag).Contains('-') : _defined == 1;
            set
            {
                if (IsDefined == value && _defined != 0)
                    return;
                _defined = value ? (byte)1 : (byte)2;
                MarkDirty(NodeFlags.StyleDirty);
            }
        }

        /// <summary>The slot this element or text's parent's shadow root assigns it to; null when its parent is no host or assigns it nowhere.</summary>
        public Element AssignedSlot => FlatTree.SlotOf(this);

        /// <summary>
        /// An attribute changed where shadow trees are: a host's child's <c>slot</c> or a slot's <c>name</c> moves
        /// assignments; any change in a shadow tree, or of a host, restyles the element's subtree, as the document's
        /// invalidation index does not know the shadow trees' rules (Tech-Debt: a scoped index).
        /// </summary>
        private void ShadowAttributeChanged(int name)
        {
            string attribute = Document.Atoms.Name(name);
            if (attribute == "slot" && Parent is Element { ShadowRoot: { } shadow })
                FlatTree.AssignmentsChanged(shadow);
            else if (attribute == "name" && FlatTree.IsShadowSlot(this))
                FlatTree.AssignmentsChanged((ShadowRoot)FlatTree.RootOf(this));
            if (ShadowRoot != null || FlatTree.RootOf(this) is ShadowRoot || Parent is Element { ShadowRoot: not null })
                MarkDirty(NodeFlags.StyleDirty);
        }
    }

    /// <summary>
    /// The flat tree (CSS Scoping 1 §2.1): a shadow host's children are its shadow root's, a slot's are the nodes assigned to
    /// it (else its own, the fallback), every other parent's its own. Style and layout walk it; the DOM's tree is unchanged.
    /// </summary>
    public static class FlatTree
    {
        /// <summary>Whether <paramref name="element"/>'s flat children differ from its children: a host, or a slot of a shadow tree.</summary>
        public static bool Redirects(Element element) => element.ShadowRoot != null || IsShadowSlot(element);

        /// <summary>A <c>slot</c> element in a shadow tree.</summary>
        public static bool IsShadowSlot(Element element)
            => element.Document.HasShadowRoots && element.Namespace == ElementNamespace.Html && element.Tag == element.Document.Atoms.Find("slot")
               && element.Tag != AtomTable.None && RootOf(element) is ShadowRoot;

        /// <summary>The flat children of <paramref name="node"/>, into <paramref name="into"/>.</summary>
        public static void Children(ParentNode node, List<Node> into)
        {
            if (node is Element { ShadowRoot: { } root })
            {
                for (Node child = root.FirstChild; child != null; child = child.NextSibling)
                    into.Add(child);
                return;
            }
            if (node is Element slot && IsShadowSlot(slot))
            {
                var root2 = (ShadowRoot)RootOf(slot);
                int before = into.Count;
                root2.AssignedNodes(slot, into);
                if (into.Count > before)
                    return;
            }
            for (Node child = node.FirstChild; child != null; child = child.NextSibling)
                into.Add(child);
        }

        /// <summary>
        /// The element above <paramref name="element"/> for what climbs from an input's target (hover, focus within, links,
        /// scrolling): its parent element, or the host for a shadow root's child.
        /// </summary>
        public static Element ParentElement(Element element) => element.Parent as Element ?? (element.Parent as ShadowRoot)?.Host;

        /// <summary>The root of <paramref name="node"/>'s tree: its document, a shadow root, or the topmost parent of a detached node.</summary>
        public static Node RootOf(Node node)
        {
            while (node.Parent != null)
                node = node.Parent;
            return node;
        }

        /// <summary>The slot <paramref name="node"/> is assigned to: its parent is a host whose shadow tree has one for it.</summary>
        public static Element SlotOf(Node node) => node.Parent is Element { ShadowRoot: { } root } ? root.SlotOf(node) : null;

        /// <summary>
        /// The node's parent in the flat tree, which dirty marks climb: its assigned slot for a host's child (null when it is
        /// assigned nowhere: it is not rendered), the host for a shadow root, else its parent.
        /// </summary>
        internal static ParentNode FlatParent(Node node)
        {
            ParentNode parent = node.Parent;
            if (parent is ShadowRoot root)
                return root.Host;
            if (parent is Element { ShadowRoot: { } shadow })
                return shadow.SlotOf(node);
            return parent;
        }

        /// <summary>The next node after <paramref name="node"/> in tree order within <paramref name="root"/>'s tree; null after the last.</summary>
        internal static Node NextInShadow(Node node, ParentNode root)
        {
            if (node is ParentNode { FirstChild: { } first })
                return first;
            for (; node != null && node != root; node = node.Parent)
            {
                if (node.NextSibling is { } next)
                    return next;
            }
            return null;
        }

        /// <summary>The slots of <paramref name="root"/>'s tree restyled and laid out again: their assigned nodes may have changed.</summary>
        internal static void AssignmentsChanged(ShadowRoot root)
        {
            root.Host.Document.TreeVersion++;
            for (Node n = root.FirstChild; n != null; n = NextInShadow(n, root))
            {
                if (n is Element e && IsShadowSlot(e))
                    e.MarkDirty(NodeFlags.StyleDirty | NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            }
            root.Host.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
        }

        /// <summary>Whether <paramref name="node"/> is or holds a <c>slot</c> element.</summary>
        internal static bool HasSlot(Node node)
        {
            if (node is not Element element)
                return false;
            int slot = element.Document.Atoms.Find("slot");
            if (slot == AtomTable.None)
                return false;
            for (Node n = element; n != null; n = NextInShadow(n, element))
            {
                if (n is Element e && e.Tag == slot)
                    return true;
            }
            return false;
        }

        /// <summary>Marks a host's light children's subtrees style-dirty: what an assignment or a sheet change can restyle.</summary>
        internal static void MarkSubtree(Element host)
        {
            for (Node child = host.FirstChild; child != null; child = child.NextSibling)
            {
                if (child is Element e)
                    e.MarkDirty(NodeFlags.StyleDirty | NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            }
        }
    }
}
