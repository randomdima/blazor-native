using System;
using System.Collections.Generic;
using BlazorNative.Dom;

namespace BlazorNative.Css
{
    public enum SimpleSelectorKind : byte
    {
        Type,
        Id,
        Class,
        AttributeExists,
        /// <summary>[a=v]</summary>
        AttributeEquals,
        /// <summary>[a~=v]: v is one of the value's white-space-separated words.</summary>
        AttributeIncludes,
        /// <summary>[a|=v]: the value is v or starts with "v-".</summary>
        AttributeDashMatch,
        AttributePrefix,
        AttributeSuffix,
        AttributeSubstring,
        Root,
        FirstChild,
        LastChild,
        OnlyChild,
        FirstOfType,
        LastOfType,
        Empty,

        /// <summary>An interactive pseudo-class: <see cref="SimpleSelector.Atom"/> is the <see cref="ElementState"/> flag it tests.</summary>
        State,

        /// <summary><c>:any-link</c> and <c>:link</c>: an <c>a</c> or <c>area</c> with an <c>href</c> (no history is kept, so nothing is <c>:visited</c>).</summary>
        AnyLink,

        /// <summary>Matches nothing: <c>:visited</c>, valid so that selector lists naming it keep their other selectors.</summary>
        Never,

        /// <summary><c>:disabled</c>: <see cref="Element.IsDisabled"/>; <see cref="SimpleSelector.Atom"/> is the attribute whose change restyles it.</summary>
        Disabled,

        /// <summary><c>:enabled</c>: an element that <see cref="Element.CanBeDisabled"/>, not disabled.</summary>
        Enabled,

        /// <summary><c>:not(S)</c>: none of <see cref="SimpleSelector.Arguments"/> matches.</summary>
        Not,

        /// <summary><c>:is(S)</c>: one of <see cref="SimpleSelector.Arguments"/> matches; its specificity is the most specific argument's.</summary>
        Is,

        /// <summary><c>:where(S)</c>: as <see cref="Is"/>, with no specificity.</summary>
        Where,

        /// <summary>
        /// <c>:nth-child(An+B [of S])</c>: the element's position among its siblings (those matching
        /// <see cref="SimpleSelector.Arguments"/> if given), counted from 1, is <c>An+B</c> for some n ≥ 0.
        /// </summary>
        NthChild,

        /// <summary><c>:nth-last-child(An+B [of S])</c>: as <see cref="NthChild"/>, counted from the last sibling.</summary>
        NthLastChild,

        /// <summary><c>:nth-of-type(An+B)</c>: the position among siblings of the same type.</summary>
        NthOfType,

        /// <summary><c>:nth-last-of-type(An+B)</c>: as <see cref="NthOfType"/>, counted from the last.</summary>
        NthLastOfType,

        /// <summary>
        /// <c>:host</c> and <c>:host(S)</c> (CSS Scoping 1 §3.2.1): the shadow host, seen from its shadow tree's rules, where
        /// it is featureless: a compound with it matches only the host, and its other tests are <see cref="SimpleSelector.Arguments"/>.
        /// </summary>
        Host,

        /// <summary><c>:defined</c> (HTML §4.16.3): an element that is not a custom element waiting for its definition (<see cref="Element.IsDefined"/>).</summary>
        Defined,

        /// <summary>
        /// <c>:has(R)</c> (Selectors 4 §4.5, Web-Pages-Plan.md WE17): an element one of <see cref="SimpleSelector.Arguments"/>
        /// matches relative to; <see cref="SimpleSelector.Value"/> holds each argument's leading combinator, ' ' (a descendant),
        /// '>', '+' or '~'.
        /// </summary>
        Has,

        /// <summary>
        /// <c>:scope</c> (Selectors 4 §14.1): the scoping root, the element a query runs from (<see cref="Selector.QueryScope"/>);
        /// with none (a style sheet, a query from the document), the root element, as <c>:root</c>.
        /// </summary>
        Scope,
    }

    /// <summary>
    /// One test of a compound selector: its kind, the atom it names (tag, id, class, attribute) and an attribute selector's
    /// value; a functional pseudo-class's selector list (<see cref="Arguments"/>), and the <c>An+B</c> of an <c>nth</c> one
    /// (<see cref="Step"/> A, <see cref="Offset"/> B).
    /// </summary>
    /// <remarks>
    /// 16 bytes (Memory-Plan.md ME8): an attribute selector's value, a functional pseudo-class's arguments or an
    /// <c>nth</c> one's step, offset and arguments share one reference, as no test has two of them.
    /// </remarks>
    public readonly struct SimpleSelector : IEquatable<SimpleSelector>
    {
        private readonly object _data;
        private readonly int _atom;
        private readonly SimpleSelectorKind _kind;
        private readonly bool _ignoreCase;

        public SimpleSelector(SimpleSelectorKind Kind, int Atom = AtomTable.None, string Value = null, bool IgnoreCase = false,
            Selector[] Arguments = null, int Step = 0, int Offset = 0)
        {
            _kind = Kind;
            _atom = Atom;
            _ignoreCase = IgnoreCase;
            _data = Step != 0 || Offset != 0 || (Value != null && Arguments != null) ? new Rare(Value, Arguments, Step, Offset) : Value ?? (object)Arguments;
        }

        /// <summary>What a test with more than one of a value, arguments and an <c>An+B</c> keeps.</summary>
        private sealed record Rare(string Value, Selector[] Arguments, int Step, int Offset);

        public SimpleSelectorKind Kind => _kind;
        public int Atom => _atom;
        public bool IgnoreCase => _ignoreCase;
        public string Value => _data as string ?? (_data as Rare)?.Value;
        public Selector[] Arguments => _data as Selector[] ?? (_data as Rare)?.Arguments;
        public int Step => (_data as Rare)?.Step ?? 0;
        public int Offset => (_data as Rare)?.Offset ?? 0;

        public bool Equals(SimpleSelector other)
            => _kind == other._kind && _atom == other._atom && _ignoreCase == other._ignoreCase && Value == other.Value
               && Arguments == other.Arguments && Step == other.Step && Offset == other.Offset;

        public override bool Equals(object obj) => obj is SimpleSelector other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(_kind, _atom, _ignoreCase, Value, Arguments, Step, Offset);

        public static bool operator ==(SimpleSelector left, SimpleSelector right) => left.Equals(right);
        public static bool operator !=(SimpleSelector left, SimpleSelector right) => !left.Equals(right);

        public override string ToString() => $"{Kind} {Atom} {Value}";
    }

    /// <summary>The pseudo-element a selector's subject is, if any (CSS Pseudo-Elements 4): what it styles instead of the element.</summary>
    public enum PseudoElement : byte
    {
        None,

        /// <summary><c>::before</c> (or the old <c>:before</c>): generated content at the start of the element's content.</summary>
        Before,

        /// <summary><c>::after</c>: at its end.</summary>
        After,

        /// <summary>A list item's marker (<c>::marker</c>; no selector names it yet): its bullet or number.</summary>
        Marker,

        /// <summary>
        /// <c>::slotted(S)</c> (CSS Scoping 1 §3.2.2): an element assigned to the slot the selector's subject matches, which
        /// passes <see cref="Selector.Slotted"/>; it styles that element itself.
        /// </summary>
        Slotted,

        /// <summary><c>::part(name)</c> (CSS Shadow Parts 1): an element of the subject's shadow tree whose <c>part</c> names <see cref="Selector.Part"/>.</summary>
        Part,
    }

    /// <summary>
    /// Siblings an insertion or removal may change the match of (<see cref="Selector.AddSiblingReaches"/>): up to
    /// <see cref="After"/> elements after the place and <see cref="Before"/> before it, those that pass <see cref="Key"/>
    /// (any, when null). <see cref="AtSubject"/>: they are matched against the selector's subject.
    /// </summary>
    internal readonly record struct SiblingReach(int After, int Before, SimpleSelector? Key, bool AtSubject);

    /// <summary>How a compound relates to the one right of it.</summary>
    public enum Combinator : byte
    {
        Descendant,
        Child,
        NextSibling,
        SubsequentSibling,
    }

    /// <summary>
    /// A complex selector compiled for matching right to left (UI-Engine-Plan.md §4.4): its compounds from the subject
    /// leftwards, each a slice of <see cref="Simples"/>; the combinator to the left of each but the last.
    /// </summary>
    public sealed class Selector
    {
        internal Selector(SimpleSelector[] simples, int[] compoundStarts, Combinator[] combinators, int[] ancestorAtoms, PseudoElement pseudoElement = PseudoElement.None,
            Selector[] slotted = null, string part = null)
        {
            Slotted = slotted;
            Part = part;
            Simples = simples;
            CompoundStarts = compoundStarts;
            Combinators = combinators;
            AncestorAtoms = ancestorAtoms;
            PseudoElement = pseudoElement;
            Specificity = ComputeSpecificity(simples) + (pseudoElement != PseudoElement.None ? 1 : 0) + MostSpecific(slotted);     // a pseudo-element counts as a type
            for (int c = 1; c < Math.Min(CompoundCount, 64); c++)
            {
                if (combinators[c - 1] == Combinator.SubsequentSibling && NeedsTransientState(Compound(c)))
                    _candidatesInState |= 1UL << c;
            }
        }

        // Bit c: compound c, left of a ~, needs a transient state, so its candidates are looked up (EarlierSiblingInStateMatches).
        private readonly ulong _candidatesInState;

        /// <summary>The pseudo-element the selector styles; <see cref="Matches"/> tells whether its originating element matches.</summary>
        public PseudoElement PseudoElement { get; }

        /// <summary><c>::slotted()</c>'s argument: what a slotted element must match; null for another selector.</summary>
        public Selector[] Slotted { get; }

        /// <summary><c>::part()</c>'s name; null for another selector.</summary>
        public string Part { get; }

        /// <summary>Whether the subject's compound is a <c>:host</c> one: the selector matches only a host, from its shadow tree's rules.</summary>
        public bool IsHostSubject
        {
            get
            {
                foreach (SimpleSelector simple in Compound(0))
                {
                    if (simple.Kind == SimpleSelectorKind.Host)
                        return true;
                }
                return false;
            }
        }

        /// <summary>Whether <paramref name="host"/>, as its shadow tree's rules see it (featureless but for <c>:host</c>), matches.</summary>
        public bool MatchesHost(Element host) => MatchesFrom(0, host, viaHost: true);

        /// <summary>The compounds' tests, subject first; compound <c>c</c> is <c>Simples[CompoundStarts[c]..CompoundStarts[c + 1]]</c>.</summary>
        public SimpleSelector[] Simples { get; }
        public int[] CompoundStarts { get; }

        /// <summary><c>Combinators[c]</c> joins compound <c>c</c> to compound <c>c + 1</c>, its left.</summary>
        public Combinator[] Combinators { get; }

        /// <summary>(ids, classes and attributes and pseudo-classes, types) as <c>a &lt;&lt; 20 | b &lt;&lt; 10 | c</c>.</summary>
        public int Specificity { get; }

        /// <summary>The scoping root <c>:scope</c> matches while a query runs on this thread (<see cref="SelectorQuery"/>); null outside one.</summary>
        [ThreadStatic] internal static Element QueryScope;

        /// <summary>Atoms (tags, ids, classes) some ancestor of a matching element must have: what the ancestor filter checks first (§4.5).</summary>
        public int[] AncestorAtoms { get; }

        public int CompoundCount => CompoundStarts.Length - 1;

        /// <summary>Whether matching looks at siblings or children: a sibling combinator or a structural pseudo-class, its arguments' included.</summary>
        public bool IsStructural
        {
            get
            {
                foreach (Combinator combinator in Combinators)
                {
                    if (combinator is Combinator.NextSibling or Combinator.SubsequentSibling)
                        return true;
                }
                foreach (SimpleSelector simple in Simples)
                {
                    if (simple.Kind is SimpleSelectorKind.FirstChild or SimpleSelectorKind.LastChild or SimpleSelectorKind.OnlyChild
                        or SimpleSelectorKind.FirstOfType or SimpleSelectorKind.LastOfType or SimpleSelectorKind.Empty
                        or SimpleSelectorKind.NthChild or SimpleSelectorKind.NthLastChild or SimpleSelectorKind.NthOfType or SimpleSelectorKind.NthLastOfType)
                        return true;
                    if (simple.Arguments != null)
                    {
                        foreach (Selector argument in simple.Arguments)
                        {
                            if (argument.IsStructural)
                                return true;
                        }
                    }
                }
                return false;
            }
        }

        /// <summary>
        /// Adds to <paramref name="reaches"/> which siblings of an element inserted among them, or removed from them, may match
        /// differently (Performance-Plan.md P10, Tech-Debt S58): how many elements after it and before it
        /// (<see cref="int.MaxValue"/> for every one), each with the key a sibling must have to be one of them. A compound's
        /// own tests reach after (<c>:first-child</c>, <c>:only-child</c>: one; <c>:nth-child()</c>, <c>:nth-of-type()</c>,
        /// <c>:first-of-type</c>: every one) and before (<c>:last-child</c>, <c>:only-child</c>: one; the <c>nth-last</c>
        /// pseudo-classes and <c>:last-of-type</c>: every one). Sibling combinators between a compound and the next
        /// descendant or child combinator towards the subject carry that further after (<c>+</c> by one, <c>~</c> to every
        /// one), and reach after by themselves: the inserted element may be the one a compound left of them matches. What
        /// is reached is an element matching the compound ending that run of sibling combinators, so the key is that
        /// compound's (<see cref="KeyOf"/>), restyled with its subtree. An argument's reach whose run ends at its subject is
        /// its compound's; one whose run ends further left keeps its own key, its element holding the compound's in its
        /// subtree. <c>:empty</c> is not here: a change of emptiness is the parent's (<see cref="ParentNode.EmptinessChanged"/>).
        /// </summary>
        internal void AddSiblingReaches(List<SiblingReach> reaches)
        {
            var arguments = new List<SiblingReach>();
            for (int compound = 0; compound < CompoundCount; compound++)
            {
                int end = compound, distance = 0;
                for (; end > 0 && Combinators[end - 1] is Combinator.NextSibling or Combinator.SubsequentSibling; end--)
                    distance = Combinators[end - 1] == Combinator.SubsequentSibling ? int.MaxValue : Plus(distance, 1);
                SimpleSelector? key = KeyOf(Compound(end));
                (int after, int before) = (distance, 0);
                foreach (SimpleSelector simple in Compound(compound))
                {
                    (int ownAfter, int ownBefore) = OwnReach(simple.Kind);
                    after = Math.Max(after, ownAfter > 0 ? Plus(ownAfter, distance) : 0);
                    before = Math.Max(before, ownBefore);
                    foreach (Selector argument in simple.Arguments ?? [])
                    {
                        arguments.Clear();
                        argument.AddSiblingReaches(arguments);
                        foreach (SiblingReach reach in arguments)
                        {
                            if (!reach.AtSubject)
                                reaches.Add(reach);
                            else
                            {
                                after = Math.Max(after, reach.After > 0 ? Plus(reach.After, distance) : 0);
                                before = Math.Max(before, reach.Before);
                            }
                        }
                    }
                }
                if (after > 0 || before > 0)
                    reaches.Add(new SiblingReach(after, before, key, AtSubject: end == 0));
            }

            static int Plus(int a, int b) => a == int.MaxValue || b == int.MaxValue ? int.MaxValue : a + b;
        }

        private static (int After, int Before) OwnReach(SimpleSelectorKind kind) => kind switch
        {
            SimpleSelectorKind.FirstChild => (1, 0),
            SimpleSelectorKind.LastChild => (0, 1),
            SimpleSelectorKind.OnlyChild => (1, 1),
            SimpleSelectorKind.FirstOfType or SimpleSelectorKind.NthChild or SimpleSelectorKind.NthOfType => (int.MaxValue, 0),
            SimpleSelectorKind.LastOfType or SimpleSelectorKind.NthLastChild or SimpleSelectorKind.NthLastOfType => (0, int.MaxValue),
            _ => (0, 0),
        };

        public ReadOnlySpan<SimpleSelector> Compound(int index) => Simples.AsSpan(CompoundStarts[index], CompoundStarts[index + 1] - CompoundStarts[index]);

        /// <summary>The subject's most selective test for bucketing: an id, else a class, else a type; null for a subject with none.</summary>
        public SimpleSelector? SubjectKey => KeyOf(Compound(0));

        /// <summary>A compound's most selective test that an element must pass itself: an id, else a class, else a type; null for none.</summary>
        internal static SimpleSelector? KeyOf(ReadOnlySpan<SimpleSelector> compound)
        {
            SimpleSelector? best = null;
            foreach (SimpleSelector simple in compound)
            {
                int rank = simple.Kind switch { SimpleSelectorKind.Id => 3, SimpleSelectorKind.Class => 2, SimpleSelectorKind.Type => 1, _ => 0 };
                int bestRank = best?.Kind switch { SimpleSelectorKind.Id => 3, SimpleSelectorKind.Class => 2, SimpleSelectorKind.Type => 1, _ => 0 };
                if (rank > bestRank)
                    best = simple;
            }
            return best;
        }

        /// <remarks>
        /// <c>:not()</c> and <c>:is()</c> count as their most specific argument, <c>:where()</c> as nothing, and an
        /// <c>nth</c> pseudo-class as one pseudo-class plus its <c>of S</c>'s most specific selector (Selectors 4 §17).
        /// </remarks>
        private static int ComputeSpecificity(SimpleSelector[] simples)
        {
            int a = 0, b = 0, c = 0;
            foreach (SimpleSelector simple in simples)
            {
                switch (simple.Kind)
                {
                    case SimpleSelectorKind.Id:
                        a++;
                        break;
                    case SimpleSelectorKind.Type:
                        c++;
                        break;
                    case SimpleSelectorKind.Where:
                        break;
                    case SimpleSelectorKind.Not or SimpleSelectorKind.Is or SimpleSelectorKind.Has:
                        Add(MostSpecific(simple.Arguments));
                        break;
                    default:
                        b++;
                        Add(MostSpecific(simple.Arguments));
                        break;
                }
            }
            return Math.Min(a, 1023) << 20 | Math.Min(b, 1023) << 10 | Math.Min(c, 1023);

            void Add(int specificity)
            {
                a += specificity >> 20;
                b += (specificity >> 10) & 1023;
                c += specificity & 1023;
            }
        }

        private static int MostSpecific(Selector[] selectors)
        {
            int most = 0;
            if (selectors != null)
            {
                foreach (Selector selector in selectors)
                    most = Math.Max(most, selector.Specificity);
            }
            return most;
        }

        /// <summary>
        /// Whether an argument of <c>:has()</c> matches an element in its relation to <paramref name="element"/>: a descendant,
        /// a child, the next sibling or a later one; an argument of several compounds matches its subject there, the rest of it
        /// anywhere above (not anchored at <paramref name="element"/>, Tech-Debt E35).
        /// </summary>
        private static bool MatchesHas(SimpleSelector has, Element element)
        {
            for (int i = 0; i < has.Arguments.Length; i++)
            {
                Selector argument = has.Arguments[i];
                switch (has.Value[i])
                {
                    case '>':
                        for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                        {
                            if (argument.Matches(child))
                                return true;
                        }
                        break;
                    case '+':
                        if (element.NextElementSibling is { } next && argument.Matches(next))
                            return true;
                        break;
                    case '~':
                        for (Element later = element.NextElementSibling; later != null; later = later.NextElementSibling)
                        {
                            if (argument.Matches(later))
                                return true;
                        }
                        break;
                    default:
                        for (Node node = element.FirstChild; node != null; node = Next(node, element))
                        {
                            if (node is Element descendant && argument.Matches(descendant))
                                return true;
                        }
                        break;
                }
            }
            return false;

            static Node Next(Node node, Element root)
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
        }

        private static bool AnyMatches(Selector[] selectors, Element element)
        {
            foreach (Selector selector in selectors)
            {
                if (selector.Matches(element))
                    return true;
            }
            return false;
        }

        /// <summary>Whether <paramref name="element"/> matches: right to left, trying each candidate ancestor or sibling where a combinator allows several.</summary>
        public bool Matches(Element element) => MatchesFrom(0, element);

        private bool MatchesFrom(int compound, Element element) => MatchesFrom(compound, element, viaHost: false);

        /// <param name="viaHost">
        /// <paramref name="element"/> is the shadow host, seen from inside its shadow tree (a combinator crossed the shadow
        /// root, or the subject is matched as the host): only a <c>:host</c> compound matches it, and it has no siblings.
        /// </param>
        private bool MatchesFrom(int compound, Element element, bool viaHost)
        {
            if (!MatchesCompound(Compound(compound), element, viaHost))
                return false;
            if (compound == CompoundCount - 1)
                return true;
            switch (Combinators[compound])
            {
                case Combinator.Child:
                    if (viaHost)
                        return false;
                    return element.Parent is Element parent ? MatchesFrom(compound + 1, parent)
                        : element.Parent is ShadowRoot root && MatchesFrom(compound + 1, root.Host, viaHost: true);
                case Combinator.Descendant:
                    if (viaHost)
                        return false;
                    ParentNode ancestor = element.Parent;
                    for (; ancestor is Element candidate; ancestor = candidate.Parent)
                    {
                        if (MatchesFrom(compound + 1, candidate))
                            return true;
                    }
                    return ancestor is ShadowRoot shadow && MatchesFrom(compound + 1, shadow.Host, viaHost: true);
                case Combinator.NextSibling when viaHost:
                    return false;
                case Combinator.SubsequentSibling when viaHost:
                    return false;
                case Combinator.NextSibling:
                    return element.PreviousElementSibling is Element previous && MatchesFrom(compound + 1, previous);
                default:
                    Element earlier = element.PreviousElementSibling;
                    if (earlier == null)
                        return false;
                    Document document = element.Document;
                    if (compound + 1 < 64 && (_candidatesInState & 1UL << (compound + 1)) != 0 && document.SiblingsByState)
                    {
                        int position = element.Positions.Position;
                        if (document.InTransientState.Count < position - 1)
                            return EarlierSiblingInStateMatches(compound + 1, element, position);
                    }
                    if (document.SiblingScans.Active)
                        return EarlierSiblingMatches(compound + 1, element, earlier, document.SiblingScans);
                    return EarlierSiblingWalked(compound + 1, earlier, document.SiblingScans);
            }
        }

        private bool EarlierSiblingWalked(int compound, Element earlier, SiblingScans scans)
        {
            for (Element sibling = earlier; sibling != null; sibling = sibling.PreviousElementSibling)
            {
                if (PerformanceDiagnostics.Enabled)
                    scans.Tried++;
                if (MatchesFrom(compound, sibling))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Whether an earlier sibling of <paramref name="element"/> matches from <paramref name="compound"/>, left of a
        /// <c>~</c>, in a pass (Tech-Debt S56): the answer of the sibling asked last, carried forward over the siblings up
        /// to the element. The first asked walks back. Once one is asked before the last, the pass's answers for the
        /// parent come from a scan by position instead.
        /// </summary>
        private bool EarlierSiblingMatches(int compound, Element element, Element earlier, SiblingScans scans)
        {
            int slot = scans.Find(this, compound, element.Parent);
            SiblingScans.Scan scan = scans[slot];
            if (!scan.ByPosition)
            {
                bool found = scan.Answer != 0, reached = scan.Asked == null;
                if (reached)
                    found = EarlierSiblingWalked(compound, earlier, scans);
                else
                {
                    for (Element sibling = scan.Asked; sibling != null; sibling = sibling.NextElementSibling)
                    {
                        if (sibling == element)
                        {
                            reached = true;
                            break;
                        }
                        if (!found)
                        {
                            if (PerformanceDiagnostics.Enabled)
                                scans.Tried++;
                            found = MatchesFrom(compound, sibling);
                        }
                    }
                }
                ref SiblingScans.Scan stored = ref scans[slot];
                if (reached)
                {
                    (stored.Asked, stored.Answer) = (element, found ? 1 : 0);
                    return found;
                }
                stored.ByPosition = true;
            }
            return EarlierSiblingScanned(compound, element.Parent, element.Positions.Position, slot, scans);
        }

        /// <summary>Whether one of <paramref name="parent"/>'s children before <paramref name="position"/> matches from <paramref name="compound"/>: the scan in <paramref name="slot"/> is extended up to there.</summary>
        private bool EarlierSiblingScanned(int compound, ParentNode parent, int position, int slot, SiblingScans scans)
        {
            SiblingScans.Scan scan = scans[slot];
            if (scan.Found != 0)
                return scan.Found < position;
            if (scan.Scanned >= position - 1)
                return false;
            Element last = scan.Last, sibling = last == null ? parent.FirstElementChild : last.NextElementSibling;
            int at = scan.Scanned + 1, found = 0;
            for (; at < position; at++, last = sibling, sibling = sibling.NextElementSibling)
            {
                if (PerformanceDiagnostics.Enabled)
                    scans.Tried++;
                if (MatchesFrom(compound, sibling))
                {
                    (found, last) = (at, sibling);
                    break;
                }
            }
            ref SiblingScans.Scan stored = ref scans[slot];
            (stored.Last, stored.Scanned, stored.Found) = (last, found != 0 ? found : position - 1, found);
            return found != 0;
        }

        /// <summary>
        /// Whether an earlier sibling of <paramref name="element"/> matches from <paramref name="compound"/>, which needs a
        /// transient state (Performance-Plan.md P20): only the few elements in one can, so they are tried instead of every
        /// earlier sibling. The caller walks instead where the element has fewer earlier siblings than there are of those.
        /// </summary>
        private bool EarlierSiblingInStateMatches(int compound, Element element, int position)
        {
            ParentNode parent = element.Parent;
            foreach (Element candidate in element.Document.InTransientState)
            {
                if (candidate.Parent == parent && candidate.Positions.Position < position && MatchesFrom(compound, candidate))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Whether every element matching <paramref name="compound"/> has one of <see cref="Element.TransientStates"/>: it
        /// tests one of them, or is <c>:is()</c> or <c>:where()</c> of selectors whose subjects all do.
        /// </summary>
        private static bool NeedsTransientState(ReadOnlySpan<SimpleSelector> compound)
        {
            foreach (SimpleSelector simple in compound)
            {
                if (simple.Kind == SimpleSelectorKind.State && simple.Atom != 0 && ((ElementState)simple.Atom & ~Element.TransientStates) == 0)
                    return true;
                if (simple.Kind is SimpleSelectorKind.Is or SimpleSelectorKind.Where && simple.Arguments is { Length: > 0 } arguments
                    && Array.TrueForAll(arguments, argument => NeedsTransientState(argument.Compound(0))))
                    return true;
            }
            return false;
        }

        /// <summary>The element states the compound tests (its interactive pseudo-classes), those inside its functional pseudo-classes too.</summary>
        private static ElementState StatesIn(ReadOnlySpan<SimpleSelector> compound)
        {
            ElementState states = ElementState.None;
            foreach (SimpleSelector simple in compound)
            {
                if (simple.Kind == SimpleSelectorKind.State)
                    states |= (ElementState)simple.Atom;
                if (simple.Arguments == null)
                    continue;
                foreach (Selector argument in simple.Arguments)
                {
                    for (int c = 0; c < argument.CompoundCount; c++)
                        states |= StatesIn(argument.Compound(c));
                }
            }
            return states;
        }

        /// <summary>
        /// Whether <paramref name="element"/> matches compound <paramref name="compound"/> with its state tests taken as true:
        /// whether a state change can make it match. A functional pseudo-class that tests a state is taken as true, but for
        /// <c>:is()</c> and <c>:where()</c>, which need one argument whose own compound could match the same way: GitHub's
        /// <c>:is(.x:hover, …) .y</c> otherwise restyled every hovered element's subtree, the root's too (Web-Pages-Plan.md WE19).
        /// </summary>
        internal bool MatchesCompoundIgnoringState(int compound, Element element)
        {
            foreach (SimpleSelector simple in Compound(compound))
            {
                if (simple.Kind is SimpleSelectorKind.Is or SimpleSelectorKind.Where && simple.Arguments != null
                    && StatesIn(new ReadOnlySpan<SimpleSelector>(in simple)) != ElementState.None)
                {
                    // An argument of several compounds relates other elements: it may match whatever this one is.
                    if (!Array.Exists(simple.Arguments, a => a.CompoundCount > 1 || a.MatchesCompoundIgnoringState(0, element)))
                        return false;
                    continue;
                }
                if (simple.Kind == SimpleSelectorKind.State
                    || (simple.Arguments != null && StatesIn(new ReadOnlySpan<SimpleSelector>(in simple)) != ElementState.None))
                    continue;
                if (!MatchesSimple(simple, element))
                    return false;
            }
            return true;
        }

        private static bool MatchesCompound(ReadOnlySpan<SimpleSelector> compound, Element element) => MatchesCompound(compound, element, viaHost: false);

        private static bool MatchesCompound(ReadOnlySpan<SimpleSelector> compound, Element element, bool viaHost)
        {
            bool host = false;
            foreach (SimpleSelector simple in compound)
            {
                if (simple.Kind == SimpleSelectorKind.Host)
                {
                    if (!viaHost || element.ShadowRoot == null || simple.Arguments != null && !AnyMatches(simple.Arguments, element))
                        return false;
                    host = true;
                }
                else if (viaHost || !MatchesSimple(simple, element))
                    return false;          // the host is featureless from its shadow tree but for :host
            }
            return !viaHost || host;
        }

        private static bool MatchesSimple(in SimpleSelector simple, Element element)
        {
            switch (simple.Kind)
            {
                case SimpleSelectorKind.Type:
                    return element.Tag == simple.Atom;
                case SimpleSelectorKind.Id:
                    return element.Id == simple.Atom;
                case SimpleSelectorKind.Class:
                    return element.HasClass(simple.Atom);
                case SimpleSelectorKind.Root:
                    return element.Parent is Document;
                case SimpleSelectorKind.Scope:
                    return QueryScope is { } scope ? element == scope : element.Parent is Document;
                case SimpleSelectorKind.FirstChild:
                    return element.PreviousElementSibling == null;
                case SimpleSelectorKind.LastChild:
                    return element.NextElementSibling == null;
                case SimpleSelectorKind.OnlyChild:
                    return element.PreviousElementSibling == null && element.NextElementSibling == null;
                case SimpleSelectorKind.FirstOfType:
                    return element.Positions.TypePosition == 1;
                case SimpleSelectorKind.LastOfType:
                    return element.Positions.TypeFromEnd == 1;
                case SimpleSelectorKind.Empty:
                    return element.IsEmpty;
                case SimpleSelectorKind.State:
                    return ((int)element.State & simple.Atom) != 0;
                case SimpleSelectorKind.AnyLink:
                    return element.IsLink;
                case SimpleSelectorKind.Never:
                    return false;
                case SimpleSelectorKind.Disabled:
                    return element.IsDisabled;
                case SimpleSelectorKind.Enabled:
                    return element.CanBeDisabled && !element.IsDisabled;
                case SimpleSelectorKind.Not:
                    return !AnyMatches(simple.Arguments, element);
                case SimpleSelectorKind.Is or SimpleSelectorKind.Where:
                    return AnyMatches(simple.Arguments, element);
                case SimpleSelectorKind.NthChild or SimpleSelectorKind.NthLastChild or SimpleSelectorKind.NthOfType or SimpleSelectorKind.NthLastOfType:
                    return MatchesNth(simple, element);
                case SimpleSelectorKind.Host:
                    return false;          // only through MatchesCompound, as the host from its shadow tree
                case SimpleSelectorKind.Defined:
                    return element.IsDefined;
                case SimpleSelectorKind.Has:
                    return MatchesHas(simple, element);
            }
            string value = element.GetAttribute(simple.Atom);
            if (value == null)
                return false;
            StringComparison comparison = simple.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string wanted = simple.Value;
            return simple.Kind switch
            {
                SimpleSelectorKind.AttributeExists => true,
                SimpleSelectorKind.AttributeEquals => value.Equals(wanted, comparison),
                SimpleSelectorKind.AttributeIncludes => wanted.Length > 0 && !wanted.AsSpan().ContainsAny(" \t\n\f\r") && Includes(value, wanted, comparison),
                SimpleSelectorKind.AttributeDashMatch => value.Equals(wanted, comparison)
                                                         || (value.Length > wanted.Length && value[wanted.Length] == '-' && value.StartsWith(wanted, comparison)),
                SimpleSelectorKind.AttributePrefix => wanted.Length > 0 && value.StartsWith(wanted, comparison),
                SimpleSelectorKind.AttributeSuffix => wanted.Length > 0 && value.EndsWith(wanted, comparison),
                SimpleSelectorKind.AttributeSubstring => wanted.Length > 0 && value.Contains(wanted, comparison),
                _ => false,
            };
        }

        private static bool MatchesNth(in SimpleSelector simple, Element element)
        {
            if (simple.Arguments != null && !AnyMatches(simple.Arguments, element))
                return false;                                   // "of S": only elements matching S are counted, and must match
            bool fromEnd = simple.Kind is SimpleSelectorKind.NthLastChild or SimpleSelectorKind.NthLastOfType;
            int position = 1;
            if (simple.Arguments == null)
            {
                (int first, int last, int firstOfType, int lastOfType) = element.Positions;
                position = simple.Kind switch
                {
                    SimpleSelectorKind.NthChild => first,
                    SimpleSelectorKind.NthLastChild => last,
                    SimpleSelectorKind.NthOfType => firstOfType,
                    _ => lastOfType,
                };
            }
            else if (element.Document.SiblingScans.Active && element.Parent != null)
                position += SiblingsMatching(simple.Arguments, element, fromEnd, element.Document.SiblingScans);
            else
                position += SiblingsWalked(simple.Arguments, element, fromEnd, element.Document.SiblingScans);
            // position = A·n + B for an integer n ≥ 0.
            int step = simple.Step, rest = position - simple.Offset;
            return step == 0 ? rest == 0 : rest % step == 0 && rest / step >= 0;
        }

        /// <summary>How many siblings before <paramref name="element"/> (after it, <paramref name="fromEnd"/>) match one of <paramref name="arguments"/>.</summary>
        private static int SiblingsWalked(Selector[] arguments, Element element, bool fromEnd, SiblingScans scans)
        {
            int count = 0;
            for (Element sibling = fromEnd ? element.NextElementSibling : element.PreviousElementSibling; sibling != null;
                 sibling = fromEnd ? sibling.NextElementSibling : sibling.PreviousElementSibling)
            {
                if (PerformanceDiagnostics.Enabled)
                    scans.Tried++;
                if (AnyMatches(arguments, sibling))
                    count++;
            }
            return count;
        }

        /// <summary>
        /// As <see cref="SiblingsWalked"/> for an element matching one of <paramref name="arguments"/>, in a pass (Tech-Debt
        /// S56): the count of the element asked last, carried forward over the siblings up to this one. The first asked
        /// walks. Once one is asked before the last, the pass's counts for the parent come from a scan by position instead.
        /// </summary>
        private static int SiblingsMatching(Selector[] arguments, Element element, bool fromEnd, SiblingScans scans)
        {
            int slot = scans.Find(arguments, fromEnd ? 1 : 0, element.Parent);
            SiblingScans.Scan scan = scans[slot];
            if (!scan.ByPosition)
            {
                int count = scan.Answer, between = 0;
                bool reached = scan.Asked == null || scan.Asked == element;
                if (scan.Asked == null)
                    count = SiblingsWalked(arguments, element, fromEnd, scans);
                else if (!reached)
                {
                    for (Element sibling = scan.Asked.NextElementSibling; sibling != null; sibling = sibling.NextElementSibling)
                    {
                        if (sibling == element)
                        {
                            reached = true;
                            break;
                        }
                        if (PerformanceDiagnostics.Enabled)
                            scans.Tried++;
                        if (AnyMatches(arguments, sibling))
                            between++;
                    }
                    count = fromEnd ? count - between - 1 : count + 1 + between;    // the one asked last matched, as this one does
                }
                ref SiblingScans.Scan stored = ref scans[slot];
                if (reached)
                {
                    (stored.Asked, stored.Answer) = (element, count);
                    return count;
                }
                stored.ByPosition = true;
            }
            (int first, int last, _, _) = element.Positions;
            return SiblingsCounted(arguments, element.Parent, fromEnd ? last : first, first + last - 1, fromEnd, slot, scans) - 1;
        }

        /// <summary>
        /// How many of <paramref name="parent"/>'s <paramref name="children"/> element children up to position
        /// <paramref name="upTo"/> (from the last, <paramref name="fromEnd"/>) match one of <paramref name="arguments"/>: the
        /// scan in <paramref name="slot"/> is extended up to there.
        /// </summary>
        private static int SiblingsCounted(Selector[] arguments, ParentNode parent, int upTo, int children, bool fromEnd, int slot, SiblingScans scans)
        {
            int[] counts = scans.Counts(slot, children + 1);
            SiblingScans.Scan scan = scans[slot];
            if (scan.Scanned >= upTo)
                return counts[upTo];
            counts[0] = 0;
            Element last = scan.Last, sibling = last != null ? (fromEnd ? last.PreviousElementSibling : last.NextElementSibling)
                : fromEnd ? parent.LastChild as Element ?? parent.LastChild.PreviousElementSibling : parent.FirstElementChild;
            int count = counts[scan.Scanned];
            for (int at = scan.Scanned + 1; at <= upTo; at++)
            {
                if (PerformanceDiagnostics.Enabled)
                    scans.Tried++;
                if (AnyMatches(arguments, sibling))
                    count++;
                counts[at] = count;
                last = sibling;
                sibling = fromEnd ? sibling.PreviousElementSibling : sibling.NextElementSibling;
            }
            ref SiblingScans.Scan stored = ref scans[slot];
            (stored.Last, stored.Scanned) = (last, upTo);
            return count;
        }

        private static bool Includes(string value, string word, StringComparison comparison)
        {
            foreach (Range part in value.AsSpan().SplitAny(" \t\n\f\r"))
            {
                if (value.AsSpan(part).Equals(word, comparison))
                    return true;
            }
            return false;
        }
    }
}
