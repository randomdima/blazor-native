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

        /// <summary><c>:disabled</c>: a <c>button</c>, <c>input</c> or <c>textarea</c> with the attribute whose atom is <see cref="SimpleSelector.Atom"/> (disabled).</summary>
        Disabled,

        /// <summary><c>:enabled</c>: one of those without it.</summary>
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
    }

    /// <summary>
    /// One test of a compound selector: its kind, the atom it names (tag, id, class, attribute) and an attribute selector's
    /// value; a functional pseudo-class's selector list (<see cref="Arguments"/>), and the <c>An+B</c> of an <c>nth</c> one
    /// (<see cref="Step"/> A, <see cref="Offset"/> B).
    /// </summary>
    public readonly record struct SimpleSelector(SimpleSelectorKind Kind, int Atom = AtomTable.None, string Value = null, bool IgnoreCase = false,
        Selector[] Arguments = null, int Step = 0, int Offset = 0);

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
        internal Selector(SimpleSelector[] simples, int[] compoundStarts, Combinator[] combinators, int[] ancestorAtoms, PseudoElement pseudoElement = PseudoElement.None)
        {
            Simples = simples;
            CompoundStarts = compoundStarts;
            Combinators = combinators;
            AncestorAtoms = ancestorAtoms;
            PseudoElement = pseudoElement;
            Specificity = ComputeSpecificity(simples) + (pseudoElement != PseudoElement.None ? 1 : 0);     // a pseudo-element counts as a type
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

        /// <summary>The compounds' tests, subject first; compound <c>c</c> is <c>Simples[CompoundStarts[c]..CompoundStarts[c + 1]]</c>.</summary>
        public SimpleSelector[] Simples { get; }
        public int[] CompoundStarts { get; }

        /// <summary><c>Combinators[c]</c> joins compound <c>c</c> to compound <c>c + 1</c>, its left.</summary>
        public Combinator[] Combinators { get; }

        /// <summary>(ids, classes and attributes and pseudo-classes, types) as <c>a &lt;&lt; 20 | b &lt;&lt; 10 | c</c>.</summary>
        public int Specificity { get; }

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
                    case SimpleSelectorKind.Not or SimpleSelectorKind.Is:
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

        private bool MatchesFrom(int compound, Element element)
        {
            if (!MatchesCompound(Compound(compound), element))
                return false;
            if (compound == CompoundCount - 1)
                return true;
            switch (Combinators[compound])
            {
                case Combinator.Child:
                    return element.Parent is Element parent && MatchesFrom(compound + 1, parent);
                case Combinator.Descendant:
                    for (ParentNode ancestor = element.Parent; ancestor is Element candidate; ancestor = candidate.Parent)
                    {
                        if (MatchesFrom(compound + 1, candidate))
                            return true;
                    }
                    return false;
                case Combinator.NextSibling:
                    return element.PreviousElementSibling is Element previous && MatchesFrom(compound + 1, previous);
                default:
                    if (compound + 1 < 64 && (_candidatesInState & 1UL << (compound + 1)) != 0 && element.Document.SiblingsByState)
                    {
                        int position = element.Positions.Position;
                        if (element.Document.InTransientState.Count < position - 1)
                            return EarlierSiblingInStateMatches(compound + 1, element, position);
                    }
                    for (Element sibling = element.PreviousElementSibling; sibling != null; sibling = sibling.PreviousElementSibling)
                    {
                        if (MatchesFrom(compound + 1, sibling))
                            return true;
                    }
                    return false;
            }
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
        /// whether a state change can make it match. A functional pseudo-class that tests a state is taken as true too.
        /// </summary>
        internal bool MatchesCompoundIgnoringState(int compound, Element element)
        {
            foreach (SimpleSelector simple in Compound(compound))
            {
                if (simple.Kind == SimpleSelectorKind.State
                    || (simple.Arguments != null && StatesIn(new ReadOnlySpan<SimpleSelector>(in simple)) != ElementState.None))
                    continue;
                if (!MatchesSimple(simple, element))
                    return false;
            }
            return true;
        }

        private static bool MatchesCompound(ReadOnlySpan<SimpleSelector> compound, Element element)
        {
            foreach (SimpleSelector simple in compound)
            {
                if (!MatchesSimple(simple, element))
                    return false;
            }
            return true;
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
                    return element.Tag is KnownAtoms.A or KnownAtoms.Area && element.GetAttribute(KnownAtoms.Href) != null;
                case SimpleSelectorKind.Never:
                    return false;
                case SimpleSelectorKind.Disabled or SimpleSelectorKind.Enabled:
                    return element.Tag is KnownAtoms.Button or KnownAtoms.Input or KnownAtoms.Textarea or KnownAtoms.Select
                           && (element.GetAttribute(simple.Atom) != null) == (simple.Kind == SimpleSelectorKind.Disabled);
                case SimpleSelectorKind.Not:
                    return !AnyMatches(simple.Arguments, element);
                case SimpleSelectorKind.Is or SimpleSelectorKind.Where:
                    return AnyMatches(simple.Arguments, element);
                case SimpleSelectorKind.NthChild or SimpleSelectorKind.NthLastChild or SimpleSelectorKind.NthOfType or SimpleSelectorKind.NthLastOfType:
                    return MatchesNth(simple, element);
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
            else
            {
                for (Element sibling = fromEnd ? element.NextElementSibling : element.PreviousElementSibling; sibling != null;
                     sibling = fromEnd ? sibling.NextElementSibling : sibling.PreviousElementSibling)
                {
                    if (AnyMatches(simple.Arguments, sibling))
                        position++;
                }
            }
            // position = A·n + B for an integer n ≥ 0.
            int step = simple.Step, rest = position - simple.Offset;
            return step == 0 ? rest == 0 : rest % step == 0 && rest / step >= 0;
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
