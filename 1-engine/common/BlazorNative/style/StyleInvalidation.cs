using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Style
{
    /// <summary>Which elements a change on one element can restyle or lay out, relative to it.</summary>
    [Flags]
    internal enum Invalidation : byte
    {
        None = 0,

        /// <summary>The element; its children only where what they take from it changed (<see cref="NodeFlags.SelfStyleDirty"/>).</summary>
        Self = 1,

        /// <summary>The element and everything under it.</summary>
        Subtree = 2,

        /// <summary>The next element sibling and everything under it.</summary>
        NextSibling = 4,

        /// <summary>Every later element sibling and everything under them.</summary>
        LaterSiblings = 8,

        /// <summary>Every element sibling, earlier ones and the element too (<c>:nth-child(An+B of S)</c> counts them), and everything under them.</summary>
        AllSiblings = 16,

        /// <summary>The element's layout: an attribute layout reads itself (generated content's <c>attr()</c>, a list's numbering, a control's size).</summary>
        Layout = 32,
    }

    /// <summary>
    /// What a change of a class, an id or an attribute can make match or stop matching (Performance-Plan.md P3): for each
    /// name some selector tests, where its compounds sit relative to the subject. A name in the subject's compound restyles
    /// the element alone; in an ancestor's compound, its subtree; in a sibling's, the siblings after it. Inside a functional
    /// pseudo-class's argument, the argument's compound reaches its argument's subject, which reaches the outer subjects
    /// (<see cref="Compose"/>); inside an nth's <c>of S</c>, every sibling too. A name no selector tests restyles nothing,
    /// unless the engine reads the attribute itself. Siblings are reached only where they can match the compound ending
    /// the run of sibling combinators (<see cref="SiblingTarget"/>; Tech-Debt S56), as for states.
    /// </summary>
    /// <remarks>
    /// Built with the rule set, so it changes only with the rules (an <c>@media</c> flip), which restyles the whole document
    /// anyway. State changes use <see cref="StateTest"/>, which also checks the element can match the compound.
    /// </remarks>
    internal sealed class StyleInvalidation
    {
        /// <summary>
        /// What a change of one name reaches: <see cref="Scope"/> around the element, and the siblings <see cref="Targets"/>
        /// name, each in its scope (<see cref="TargetScopes"/> together).
        /// </summary>
        private readonly record struct NameReach(Invalidation Scope, Invalidation TargetScopes, SiblingReached[] Targets);

        /// <summary>The siblings in <see cref="Scope"/> (the next or every later one) that can match <see cref="Target"/>.</summary>
        private readonly record struct SiblingReached(Invalidation Scope, SiblingTarget Target);

        // What Add fills; null once Complete made the arrays of it (Memory-Plan.md ME10).
        private Dictionary<int, (Invalidation Scope, List<SiblingReached> Targets)> _classes = new(), _ids = new(), _attributes = new();
        private NameReach[] _byClass = [], _byId = [], _byAttribute = [];
        private readonly List<SiblingReached[]> _targetsReached = new List<SiblingReached[]>();
        private bool _testsStyle;                   // a selector tests the style attribute: its change may change what matches

        /// <summary>
        /// Restyles only what can change (<see cref="Invalidation.Self"/> where a change is tested on its subject); off, every
        /// change restyles its element's subtree as before P3, to compare against. Set by the style engine.
        /// </summary>
        public bool Narrow { get; set; } = true;

        /// <summary>Marks only the siblings a <see cref="SiblingTarget"/> can match; off, every sibling in reach. Set by the style engine.</summary>
        public bool NarrowSiblings { get; set; } = true;

        /// <summary>Matches the siblings in reach against their target with the document's sibling scans (<c>Css.SiblingScans</c>). Set by the style engine.</summary>
        public bool ScanSiblings { get; set; } = true;

        /// <summary>Indexes <paramref name="selector"/>'s names, and adds a test to <paramref name="states"/> for each compound that tests a state.</summary>
        public void Add(Selector selector, List<StateTest> states)
        {
            for (int compound = 0; compound < selector.CompoundCount; compound++)
            {
                Invalidation scope = Position(selector, compound);
                AddCompound(selector, compound, scope, selector, compound, SiblingsReached(selector, compound, scope, subject: true), states);
            }
        }

        private static bool IsSiblings(Invalidation scope) => scope is Invalidation.NextSibling or Invalidation.LaterSiblings;

        /// <summary>
        /// The siblings compound <paramref name="compound"/>, at <paramref name="scope"/> from its selector's subject, reaches:
        /// those that can match the compound ending its run of sibling combinators towards the subject. Restyled alone when
        /// that is the subject's compound and the selector is matched against the subject (<paramref name="subject"/>).
        /// </summary>
        private static SiblingTarget SiblingsReached(Selector selector, int compound, Invalidation scope, bool subject)
        {
            if (!IsSiblings(scope))
                return default;
            int end = compound;
            while (end > 0 && selector.Combinators[end - 1] is Combinator.NextSibling or Combinator.SubsequentSibling)
                end--;
            return new SiblingTarget(selector, end, Self: subject && end == 0);
        }

        /// <summary>Freezes the index into arrays by atom; nothing is added after.</summary>
        public void Complete()
        {
            _byClass = ToArray(_classes);
            _byId = ToArray(_ids);
            _byAttribute = ToArray(_attributes);
            _testsStyle = _attributes.ContainsKey(KnownAtoms.Style);
            (_classes, _ids, _attributes) = (null, null, null);
        }

        /// <summary>Whom a change on an element that compound <paramref name="compound"/> tests reaches: the subject's elements, relative to it.</summary>
        private static Invalidation Position(Selector selector, int compound)
        {
            if (compound == 0)
                return Invalidation.Self;
            Combinator right = selector.Combinators[compound - 1];
            if (right is Combinator.Descendant or Combinator.Child)
                return Invalidation.Subtree;
            // A sibling: the next one only when no other sibling combinator lies between it and the subject.
            for (int c = 0; c < compound - 1; c++)
            {
                if (selector.Combinators[c] is Combinator.NextSibling or Combinator.SubsequentSibling)
                    return Invalidation.LaterSiblings;
            }
            return right == Combinator.NextSibling ? Invalidation.NextSibling : Invalidation.LaterSiblings;
        }

        /// <summary>
        /// Indexes compound <paramref name="compound"/> of <paramref name="selector"/>, whose names a change reaches
        /// <paramref name="scope"/> from; a state it tests is invalidated only on an element that can match compound
        /// <paramref name="filterCompound"/> of <paramref name="filter"/>: the outermost compound matched against the same
        /// element (an argument of one compound is matched against its compound's element; one that relates other elements,
        /// against its own). <paramref name="siblings"/>: the siblings that a state change reaches when
        /// <paramref name="scope"/> is siblings.
        /// </summary>
        private void AddCompound(Selector selector, int compound, Invalidation scope, Selector filter, int filterCompound, SiblingTarget siblings, List<StateTest> states)
        {
            ElementState tested = ElementState.None;
            foreach (SimpleSelector simple in selector.Compound(compound))
            {
                switch (simple.Kind)
                {
                    case SimpleSelectorKind.Id:
                        Add(_ids, simple.Atom, scope, siblings);
                        break;
                    case SimpleSelectorKind.Class:
                        Add(_classes, simple.Atom, scope, siblings);
                        break;
                    case SimpleSelectorKind.AttributeExists or SimpleSelectorKind.AttributeEquals or SimpleSelectorKind.AttributeIncludes
                        or SimpleSelectorKind.AttributeDashMatch or SimpleSelectorKind.AttributePrefix or SimpleSelectorKind.AttributeSuffix
                        or SimpleSelectorKind.AttributeSubstring or SimpleSelectorKind.Disabled or SimpleSelectorKind.Enabled:
                        Add(_attributes, simple.Atom, scope, siblings);
                        break;
                    case SimpleSelectorKind.AnyLink:
                        Add(_attributes, KnownAtoms.Href, scope, siblings);
                        break;
                    case SimpleSelectorKind.State:
                        tested |= (ElementState)simple.Atom;
                        break;
                }
                // :has()'s arguments are tested on other elements: a change there restyles the elements around it (Element.HasMayChange).
                if (simple.Arguments == null || simple.Kind == SimpleSelectorKind.Has)
                    continue;
                bool nth = simple.Kind is SimpleSelectorKind.NthChild or SimpleSelectorKind.NthLastChild or SimpleSelectorKind.NthOfType or SimpleSelectorKind.NthLastOfType;
                foreach (Selector argument in simple.Arguments)
                {
                    bool relatesOthers = nth || argument.CompoundCount > 1;
                    for (int c = 0; c < argument.CompoundCount; c++)
                    {
                        // Siblings are counted against an nth's S; another compound of an argument relates another element.
                        Invalidation position = Position(argument, c);
                        Invalidation inner = nth ? scope | Invalidation.Subtree | Invalidation.AllSiblings : Compose(position, scope);
                        AddCompound(argument, c, inner, relatesOthers ? argument : filter, relatesOthers ? c : filterCompound, nth ? default : ArgumentSiblings(argument, c, position, scope), states);
                    }
                }
            }
            if (tested != ElementState.None)
                states.Add(new StateTest(filter, filterCompound, tested, scope, siblings));

            // Whom an argument's compound at position from the argument's subject reaches among the siblings, the argument
            // being matched at outer from the subject: the outer siblings where the compound is the argument's subject or
            // both are siblings (one run); the argument's own where only it is (the outer element itself, or one with its
            // subtree); none past an nth's S (outer then has AllSiblings, and no target).
            SiblingTarget ArgumentSiblings(Selector argument, int c, Invalidation position, Invalidation outer)
            {
                if (position == Invalidation.Self || (IsSiblings(position) && IsSiblings(outer)))
                    return siblings;
                return IsSiblings(position) && outer is Invalidation.Self or Invalidation.Subtree ? SiblingsReached(argument, c, position, subject: outer == Invalidation.Self) : default;
            }
        }

        /// <summary>
        /// Whom a change reaches through an argument's compound whose element is <paramref name="inner"/> from the element
        /// the argument is matched against, which is <paramref name="outer"/> from the subjects.
        /// </summary>
        private static Invalidation Compose(Invalidation inner, Invalidation outer)
        {
            if (inner == Invalidation.Self)
                return outer;
            if (inner == Invalidation.Subtree)
                return Invalidation.Subtree;                    // that element and all it relates lie under the changed one
            if ((outer & Invalidation.AllSiblings) != 0)
                return Invalidation.AllSiblings;
            return (outer & (Invalidation.NextSibling | Invalidation.LaterSiblings)) != 0 ? Invalidation.LaterSiblings : inner;
        }

        private static void Add(Dictionary<int, (Invalidation Scope, List<SiblingReached> Targets)> index, int atom, Invalidation scope, SiblingTarget siblings)
        {
            (Invalidation own, List<SiblingReached> targets) = index.GetValueOrDefault(atom);
            if (IsSiblings(scope) && siblings.Selector != null)
            {
                targets ??= new List<SiblingReached>();
                var reached = new SiblingReached(scope, siblings);
                if (!targets.Contains(reached))
                    targets.Add(reached);
            }
            else
                own |= scope;
            index[atom] = (own, targets);
        }

        private static NameReach[] ToArray(Dictionary<int, (Invalidation Scope, List<SiblingReached> Targets)> index)
        {
            int size = 0;
            foreach (int atom in index.Keys)
                size = Math.Max(size, atom + 1);
            var result = new NameReach[size];
            foreach ((int atom, (Invalidation scope, List<SiblingReached> targets)) in index)
            {
                Invalidation targetScopes = Invalidation.None;
                foreach (SiblingReached reached in targets ?? [])
                    targetScopes |= reached.Scope;
                result[atom] = new NameReach(scope, targetScopes, targets?.ToArray());
            }
            return result;
        }

        /// <summary>
        /// What a change of <paramref name="atom"/> reaches by <paramref name="index"/> around the element; the siblings it
        /// reaches only where they can match a target go to <see cref="_targetsReached"/> when <paramref name="targeted"/>.
        /// </summary>
        private Invalidation Lookup(NameReach[] index, int atom, bool targeted)
        {
            if ((uint)atom >= (uint)index.Length)
                return Invalidation.None;
            NameReach reach = index[atom];
            if (!targeted)
                return reach.Scope | reach.TargetScopes;
            if (reach.Targets != null)
                _targetsReached.Add(reach.Targets);
            return reach.Scope;
        }

        /// <summary>
        /// Attribute <paramref name="name"/> of <paramref name="element"/> changed (its id and classes already follow it;
        /// <paramref name="oldClasses"/> and <paramref name="oldId"/> are theirs before): marks what that can change.
        /// </summary>
        public void AttributeChanged(Element element, int name, int[] oldClasses, int oldId)
        {
            bool targeted = Narrow && NarrowSiblings;
            NodeFlags was = element.Flags;
            _targetsReached.Clear();
            Invalidation scope = Lookup(_byAttribute, name, targeted);
            if (name == KnownAtoms.Class)
                scope |= ClassesChanged(oldClasses, element.Classes, targeted);
            else if (name == KnownAtoms.Id)
                scope |= Lookup(_byId, oldId, targeted) | Lookup(_byId, element.Id, targeted);
            scope |= EngineReads(element, name);
            if (!Narrow)
                scope |= Invalidation.Subtree;
            Mark(element, scope);
            if ((scope & (Invalidation.LaterSiblings | Invalidation.AllSiblings)) == 0)
            {
                foreach (SiblingReached[] targets in _targetsReached)
                {
                    foreach (SiblingReached reached in targets)
                        Mark(element, reached.Scope, reached.Target);
                }
            }
            _targetsReached.Clear();
            if (name == KnownAtoms.Style && scope == Invalidation.Self && !_testsStyle && OnlyStyleAttributeDirty(was))
                element.Flags |= NodeFlags.StyleAttributeOnly;
        }

        /// <summary>Whether flags <paramref name="was"/> had the element marked for restyle by nothing but its style attribute.</summary>
        private static bool OnlyStyleAttributeDirty(NodeFlags was)
            => (was & (NodeFlags.StyleDirty | NodeFlags.SelfStyleDirty)) == 0 || (was & NodeFlags.StyleAttributeOnly) != 0;

        /// <summary>The scopes of the classes in one list and not the other.</summary>
        private Invalidation ClassesChanged(int[] before, int[] after, bool targeted)
        {
            Invalidation scope = Invalidation.None;
            foreach (int atom in before)
            {
                if (Array.IndexOf(after, atom) < 0)
                    scope |= Lookup(_byClass, atom, targeted);
            }
            foreach (int atom in after)
            {
                if (Array.IndexOf(before, atom) < 0)
                    scope |= Lookup(_byClass, atom, targeted);
            }
            return scope;
        }

        /// <summary>What the engine reads of an attribute itself, apart from selectors.</summary>
        private Invalidation EngineReads(Element element, int name)
        {
            Invalidation shown = ShowsAttribute(element.BeforeStyle, name) || ShowsAttribute(element.AfterStyle, name) ? Invalidation.Layout : Invalidation.None;
            if (name == KnownAtoms.Style)
                return Invalidation.Self | shown;                                       // the style attribute's declarations
            int tag = element.Tag;
            if (tag is KnownAtoms.Img or KnownAtoms.Canvas && name is KnownAtoms.Width or KnownAtoms.Height)
                return Invalidation.Self | Invalidation.Layout;                         // the ratio hint (style), the size hints (layout)
            if (tag == KnownAtoms.Iframe && name is KnownAtoms.Width or KnownAtoms.Height)
                return Invalidation.Layout;
            if ((tag == KnownAtoms.Li && name == KnownAtoms.Value) || (tag == KnownAtoms.Ol && name == KnownAtoms.Start)
                || (tag == KnownAtoms.Textarea && name is KnownAtoms.Rows or KnownAtoms.Cols or KnownAtoms.Placeholder)
                || (tag == KnownAtoms.Input && name is KnownAtoms.Size or KnownAtoms.Placeholder) || (tag == KnownAtoms.Select && name == KnownAtoms.Size))
                return Invalidation.Layout;
            return shown;
        }

        /// <summary>Generated content shows the attribute through <c>attr()</c>, which the box tree reads.</summary>
        private static bool ShowsAttribute(ComputedStyle generated, int name)
        {
            if (generated == null || generated.Content.Data is not ContentList content)
                return false;
            foreach (ContentPart part in content.Parts)
            {
                if (part.Attribute == name)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// As <see cref="Mark(Element, Invalidation)"/>, with the siblings in reach marked only where they can match
        /// <paramref name="siblings"/>'s compound, its state tests taken as true (Performance-Plan.md P20). One that cannot
        /// now, but could after a change of its own (a class, an insert before it), is marked by that change.
        /// </summary>
        public void Mark(Element element, Invalidation scope, in SiblingTarget siblings)
        {
            if (siblings.Selector == null || !Narrow || !NarrowSiblings)
            {
                Mark(element, scope);
                return;
            }
            NodeFlags flag = siblings.Self ? NodeFlags.SelfStyleDirty : NodeFlags.StyleDirty;
            Css.SiblingScans scans = element.Document.SiblingScans;
            bool scanning = ScanSiblings && !scans.Active;
            if (scanning)
                scans.Begin();
            try
            {
                for (Element sibling = element.NextElementSibling; sibling != null; sibling = scope == Invalidation.LaterSiblings ? sibling.NextElementSibling : null)
                {
                    if (siblings.Selector.MatchesCompoundIgnoringState(siblings.Compound, sibling))
                        sibling.MarkDirty(flag);
                }
            }
            finally
            {
                if (scanning)
                    scans.End();
            }
        }

        /// <summary>Marks the elements <paramref name="scope"/> names around <paramref name="element"/> for restyle or layout.</summary>
        public void Mark(Element element, Invalidation scope)
        {
            if (!Narrow && (scope & Invalidation.Self) != 0)
                scope |= Invalidation.Subtree;
            if ((scope & Invalidation.Subtree) != 0)
                element.MarkDirty(NodeFlags.StyleDirty);
            else if ((scope & Invalidation.Self) != 0)
                element.MarkDirty(NodeFlags.SelfStyleDirty);
            if ((scope & Invalidation.Layout) != 0)
                element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            if ((scope & Invalidation.AllSiblings) != 0 && element.Parent is Element parent)
            {
                // The element too: with :nth-last-child(odd of :not(.a ~ *)), its own .a changes whether later siblings
                // match S, and so its count.
                for (Element sibling = parent.FirstElementChild; sibling != null; sibling = sibling.NextElementSibling)
                    sibling.MarkDirty(NodeFlags.StyleDirty);
                return;
            }
            if ((scope & Invalidation.LaterSiblings) != 0)
            {
                for (Element sibling = element.NextElementSibling; sibling != null; sibling = sibling.NextElementSibling)
                    sibling.MarkDirty(NodeFlags.StyleDirty);
            }
            else if ((scope & Invalidation.NextSibling) != 0)
                element.NextElementSibling?.MarkDirty(NodeFlags.StyleDirty);
        }
    }
}
