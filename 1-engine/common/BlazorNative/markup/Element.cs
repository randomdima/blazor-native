using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BlazorNative.Dom
{
    /// <summary>
    /// What interaction makes true of an element (Interaction-Plan.md §4.2): read by the interactive pseudo-classes, set by
    /// input routing and behaviours, never through the document's API.
    /// </summary>
    [Flags]
    public enum ElementState : byte
    {
        None = 0,

        /// <summary>The pointer is over it or a descendant: <c>:hover</c>.</summary>
        Hover = 1,

        /// <summary>It, or a descendant, is being activated (a button held down on it): <c>:active</c>.</summary>
        Active = 2,
        Focus = 4,

        /// <summary>Focused, and the focus should show (moved by the keyboard): <c>:focus-visible</c>.</summary>
        FocusVisible = 8,

        /// <summary>It or a descendant has the focus: <c>:focus-within</c>.</summary>
        FocusWithin = 16,

        /// <summary>The document's URL fragment names it: <c>:target</c>.</summary>
        Target = 32,

        /// <summary>A checkbox or radio button that is checked: <c>:checked</c>.</summary>
        Checked = 64,
    }

    /// <summary>
    /// The namespace an element is in (DOM §4.9): HTML for every element the strict parser makes, SVG and MathML for those
    /// the HTML parser makes inside <c>svg</c> and <c>math</c> (WHATWG HTML §13.2.6.5).
    /// </summary>
    public enum ElementNamespace : byte
    {
        Html,
        Svg,
        MathML,
    }

    /// <summary>
    /// An element: its tag, and its attributes as atom names with string values (UI-Engine-Plan.md §4.2). The id and the
    /// classes are kept as atoms too, since selectors match on them.
    /// </summary>
    /// <remarks>
    /// Attributes live in two small parallel arrays in the order set: elements have few, and a linear scan of ints beats
    /// any map at that size. Behaviour beyond styling (what an image loads) lives in behaviour objects found by tag (U1.9),
    /// not in subclasses.
    /// </remarks>
    public sealed partial class Element : ParentNode
    {
        private static readonly int[] NoClasses = [];

        private int[] _names = [];
        private string[] _values = [];
        private int _count;

        internal Element(Document document, int tag) : base(document) => Tag = tag;

        public int Tag { get; private set; }

        /// <summary>HTML but for what the HTML parser puts inside <c>svg</c> and <c>math</c>; the tag's atom is its local name.</summary>
        public ElementNamespace Namespace { get; internal set; }

        /// <summary>The computed style, set by the style engine; null before the first style pass.</summary>
        public Style.ComputedStyle Style { get; internal set; }

        /// <summary>
        /// The custom properties in effect, set with <see cref="Style"/>: held apart from it, so a change of them alone keeps
        /// a style object whose values stay the same (Tech-Debt S60).
        /// </summary>
        public Style.CustomProperties CustomProperties { get; internal set; }

        /// <summary>The element's <c>::before</c> and <c>::after</c> styles: null when it generates no such content.</summary>
        public Style.ComputedStyle BeforeStyle { get; internal set; }
        public Style.ComputedStyle AfterStyle { get; internal set; }

        /// <summary>A list item's marker style: inherited from the item, nothing else set; null when it shows no marker.</summary>
        public Style.ComputedStyle MarkerStyle { get; internal set; }

        /// <summary>The text nodes layout last made for the element's generated content and marker; null until it makes one.</summary>
        internal Layout.GeneratedText GeneratedText;

        /// <summary>The style attribute's declarations as last parsed, and the text they came from (re-parsed when it changes).</summary>
        internal Css.CssDeclaration[] StyleAttributeDeclarations;
        internal string StyleAttributeText;

        /// <summary>The declarations came from the style engine's blocks by text, so other elements may hold the same array (Performance-Plan.md P21).</summary>
        internal bool StyleAttributeShared;

        /// <summary>Listed in <see cref="Document.SiblingsToCheck"/>: bit 1 for the reach after an insertion, 2 before.</summary>
        internal byte SiblingsToCheck;

        /// <summary>
        /// The animator's: bit i set when the animation at index i of <c>animation-name</c> ran and ended, so a restyle that
        /// keeps that name there does not start it again (CSS Animations 1 §3, Tech-Debt S158). Indices from 32 are not kept.
        /// </summary>
        internal uint AnimationsEnded;

        /// <summary>The id attribute's atom; <see cref="AtomTable.None"/> without one.</summary>
        public int Id { get; private set; } = AtomTable.None;

        /// <summary>The class attribute's names as atoms, in order, without repeats.</summary>
        public int[] Classes { get; private set; } = NoClasses;

        public ElementState State { get; private set; }

        /// <summary>The element's form-control state when it is a control (made on first use); null for any other element.</summary>
        public FormControl Control => FormControl.Of(this);

        internal FormControl ControlState;

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Element, DocumentFragment> TemplateContents = new();

        /// <summary>
        /// An HTML <c>template</c>'s contents (HTML §4.12.3): a fragment of its document's
        /// <see cref="Document.TemplateContentsOwner"/>, made on first use, the same from then on; null for any other element.
        /// </summary>
        public DocumentFragment TemplateContent
        {
            get
            {
                if (Tag != KnownAtoms.Template || Namespace != ElementNamespace.Html)
                    return null;
                if (!TemplateContents.TryGetValue(this, out DocumentFragment content))
                {
                    content = new DocumentFragment(Document.TemplateContentsOwner) { TemplateHost = this };
                    TemplateContents.Add(this, content);
                }
                return content;
            }
        }

        /// <summary>The template's contents if they were made; null otherwise, and for any other element.</summary>
        internal DocumentFragment TemplateContentIfMade
            => Tag == KnownAtoms.Template && TemplateContents.TryGetValue(this, out DocumentFragment content) ? content : null;

        /// <summary>
        /// Disabled (HTML §4.10.18.5, without fieldsets): a <c>button</c>, <c>input</c>, <c>select</c> or <c>textarea</c>
        /// with the <c>disabled</c> attribute. It takes no focus and no click, and matches <c>:disabled</c>.
        /// </summary>
        public bool IsDisabled => CanBeDisabled && GetAttribute(KnownAtoms.Disabled) != null;

        /// <summary>One of the elements <see cref="IsDisabled"/> can be true of: <c>:enabled</c> matches them when it is not.</summary>
        public bool CanBeDisabled => Tag is KnownAtoms.Button or KnownAtoms.Input or KnownAtoms.Select or KnownAtoms.Textarea;

        /// <summary>A hyperlink (HTML §4.6.1): an <c>a</c> or <c>area</c> with an <c>href</c>, as <c>:any-link</c> matches.</summary>
        public bool IsLink => Tag is KnownAtoms.A or KnownAtoms.Area && GetAttribute(KnownAtoms.Href) != null;

        /// <summary>Labelable (HTML §4.10.2): what a <c>label</c> can name: a <c>button</c>, <c>select</c>, <c>textarea</c>, or an <c>input</c> not hidden.</summary>
        public bool IsLabelable => Tag is KnownAtoms.Button or KnownAtoms.Select or KnownAtoms.Textarea
                                   || Tag == KnownAtoms.Input && FormControl.KindOf(this) != ControlKind.Hidden;

        // The element's positions among its parent's element children, counted from 1 (Performance-Plan.md P10), valid
        // while the parent's children are as they were numbered: see Positions.
        private int _position, _positionFromEnd, _typePosition, _typePositionFromEnd;

        /// <summary>
        /// The element's position among its siblings that are elements, from the first or the last, and among those of its
        /// type, as <c>:nth-child()</c>, <c>:nth-last-child()</c>, <c>:nth-of-type()</c> and <c>:nth-last-of-type()</c>
        /// count them. Worked out for every sibling at once, and again only after the parent's children change, so matching
        /// every child of a long list against them is linear in its length, not quadratic.
        /// </summary>
        internal (int Position, int FromEnd, int TypePosition, int TypeFromEnd) Positions
        {
            get
            {
                ParentNode parent = Parent;
                if (parent == null)
                    return (1, 1, 1, 1);
                if (parent.NumberedVersion != parent.ChildrenVersion)
                    Number(parent);
                return (_position, _positionFromEnd, _typePosition, _typePositionFromEnd);
            }
        }

        private void Number(ParentNode parent)
        {
            Dictionary<int, int> ofType = Document.TypeCounts;
            ofType.Clear();
            int count = 0;
            for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
            {
                ref int typeCount = ref CollectionsMarshal.GetValueRefOrAddDefault(ofType, child.Tag, out _);
                (child._position, child._typePosition) = (++count, ++typeCount);
            }
            for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
            {
                child._positionFromEnd = count - child._position + 1;
                child._typePositionFromEnd = ofType[child.Tag] - child._typePosition + 1;
            }
            parent.NumberedVersion = parent.ChildrenVersion;
        }

        /// <summary>Sets or clears <paramref name="state"/>; true when that changed it. The caller tells the style engine (StyleEngine.StateChanged).</summary>
        internal bool SetState(ElementState state, bool on)
        {
            ElementState next = on ? State | state : State & ~state;
            if (next == State)
                return false;
            bool was = (State & TransientStates) != 0, now = (next & TransientStates) != 0;
            State = next;
            if (now && !was)
                Document.TransientStateEntered(this);
            else if (was && !now)
                Document.TransientStateLeft(this);
            return true;
        }

        /// <summary>
        /// The states the pointer and the focus give, which few elements have at once: the chains from the hovered, pressed
        /// and focused elements up to the root. The document keeps those that have one (<see cref="Document.InTransientState"/>).
        /// </summary>
        internal const ElementState TransientStates = ElementState.Hover | ElementState.Active | ElementState.Focus | ElementState.FocusVisible | ElementState.FocusWithin;

        /// <summary>Clears <see cref="TransientStates"/> without telling anyone: for an element the document no longer holds.</summary>
        internal void ForgetTransientStates() => State &= ~TransientStates;

        public int AttributeCount => _count;
        public int AttributeName(int index) => _names[index];
        public string AttributeValue(int index) => _values[index];

        public bool HasClass(int atom) => Array.IndexOf(Classes, atom) >= 0;

        /// <summary>The value of the attribute named <paramref name="name"/>, or null.</summary>
        public string GetAttribute(int name)
        {
            int index = Array.IndexOf(_names, name, 0, _count);
            return index >= 0 ? _values[index] : null;
        }

        public void SetAttribute(int name, string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            int index = Array.IndexOf(_names, name, 0, _count);
            if (index < 0)
            {
                if (_count == _names.Length)
                {
                    Array.Resize(ref _names, Math.Max(4, _count * 2));
                    Array.Resize(ref _values, _names.Length);
                }
                index = _count++;
                _names[index] = name;
            }
            else if (_values[index] == value)
                return;
            _values[index] = value;
            Document.TreeVersion++;
            (int[] classes, int id) = (Classes, Id);
            Reflect(name, value);
            AttributeChanged(name, classes, id);
            if (FeedId != 0)
                Document.Feed.AttributeSet(this, name, value);
        }

        /// <summary>The parser's attribute: not set yet (the parser checked), and the element is new, so already dirty.</summary>
        internal void AddParsedAttribute(int name, string value)
        {
            if (_count == _names.Length)
            {
                Array.Resize(ref _names, Math.Max(2, _count * 2));
                Array.Resize(ref _values, _names.Length);
            }
            _names[_count] = name;
            _values[_count++] = value;
            Reflect(name, value);
        }

        public bool RemoveAttribute(int name)
        {
            int index = Array.IndexOf(_names, name, 0, _count);
            if (index < 0)
                return false;
            _count--;
            Array.Copy(_names, index + 1, _names, index, _count - index);
            Array.Copy(_values, index + 1, _values, index, _count - index);
            _values[_count] = null;
            Document.TreeVersion++;
            (int[] classes, int id) = (Classes, Id);
            Reflect(name, null);
            AttributeChanged(name, classes, id);
            if (FeedId != 0)
                Document.Feed.AttributeRemoved(this, name);
            return true;
        }

        /// <summary>
        /// Marks what the change of attribute <paramref name="name"/> can restyle or lay out (StyleInvalidation); the whole
        /// subtree before the document's first style pass, which sets the index.
        /// </summary>
        private void AttributeChanged(int name, int[] oldClasses, int oldId)
        {
            HasMayChange();
            if (Document.HasShadowRoots)
                ShadowAttributeChanged(name);
            if (Document.StyleInvalidation is { } index)
                index.AttributeChanged(this, name, oldClasses, oldId);
            else
                MarkDirty(NodeFlags.StyleDirty);
        }

        /// <summary>
        /// Where rules use <c>:has()</c> (Web-Pages-Plan.md WE17), a change of this element (its attributes, its state, its
        /// insertion or removal) may change what its ancestors, and with a sibling combinator its earlier siblings, match:
        /// each is restyled alone. Coarse, as the index does not know which <c>:has()</c> a change reaches (Tech-Debt E35).
        /// </summary>
        internal void HasMayChange()
        {
            if (!Document.HasSelectors)
                return;
            for (Element ancestor = Parent as Element; ancestor != null; ancestor = ancestor.Parent as Element)
                ancestor.MarkDirty(NodeFlags.SelfStyleDirty);
            if (Document.HasSiblingSelectors)
            {
                for (Element earlier = PreviousElementSibling; earlier != null; earlier = earlier.PreviousElementSibling)
                    earlier.MarkDirty(NodeFlags.SelfStyleDirty);
            }
        }

        /// <summary>Keeps the id and class atoms in step with their attributes.</summary>
        private void Reflect(int name, string value)
        {
            if (name == KnownAtoms.Id)
                Id = string.IsNullOrEmpty(value) ? AtomTable.None : Document.Atoms.Intern(value);
            else if (name == KnownAtoms.Class)
                Classes = value == null ? NoClasses : SplitClasses(Document.Atoms, value);
            else if (name == KnownAtoms.Type && ControlState != null)
            {
                FormControl.Retype(this);
                MarkDirty(NodeFlags.LayoutDirty);
            }
            else if (name == KnownAtoms.Src && Tag == KnownAtoms.Img)
                MarkDirty(NodeFlags.LayoutDirty);           // its image store loads the new source when layout asks
            else if (Namespace == ElementNamespace.Svg)
                Images.SvgScene.AttributeChanged(this, name);
        }

        /// <summary>
        /// The element is now <paramref name="document"/>'s (<see cref="Document.Adopt"/>): its names interned again when the
        /// atom tables differ, what it computed for <paramref name="old"/> forgotten.
        /// </summary>
        internal void Adopted(Document old, Document document)
        {
            if (old.Atoms != document.Atoms)
            {
                Tag = document.Atoms.Intern(old.Atoms.Name(Tag));
                for (int i = 0; i < _count; i++)
                    _names[i] = document.Atoms.Intern(old.Atoms.Name(_names[i]));
                Id = AtomTable.None;
                Classes = NoClasses;
                for (int i = 0; i < _count; i++)
                    Reflect(_names[i], _values[i]);
            }
            old.ListenerCount -= Listeners.Length;
            document.ListenerCount += Listeners.Length;
            if (old.InTransientState.Remove(this))
                ForgetTransientStates();
            StyleAttributeDeclarations = null;
            StyleAttributeText = null;
            StyleAttributeShared = false;
            SiblingsToCheck = 0;
            Style = BeforeStyle = AfterStyle = MarkerStyle = null;
            CustomProperties = null;
            GeneratedText = null;
            Flags = NodeFlags.StyleDirty | NodeFlags.LayoutDirty | NodeFlags.PaintDirty;
        }

        /// <summary>The class list: names separated by ASCII white space, repeats dropped.</summary>
        private static int[] SplitClasses(AtomTable atoms, string value)
        {
            int tokens = 0;
            for (int i = 0; i < value.Length; i++)
            {
                if (!IsSpace(value[i]) && (i == 0 || IsSpace(value[i - 1])))
                    tokens++;
            }
            if (tokens == 0)
                return NoClasses;
            var classes = new int[tokens];
            int count = 0;
            for (int start = 0; start < value.Length;)
            {
                if (IsSpace(value[start]))
                {
                    start++;
                    continue;
                }
                int end = start;
                while (end < value.Length && !IsSpace(value[end]))
                    end++;
                int atom = atoms.Intern(value.AsSpan(start, end - start));
                if (Array.IndexOf(classes, atom, 0, count) < 0)
                    classes[count++] = atom;
                start = end;
            }
            return count == tokens ? classes : classes[..count];
        }

        /// <summary>ASCII white space (Infra §4.6), which separates class names and collapses in an option's label.</summary>
        internal static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\f' or '\r';

        internal static readonly char[] Spaces = [' ', '\t', '\n', '\f', '\r'];
    }
}
