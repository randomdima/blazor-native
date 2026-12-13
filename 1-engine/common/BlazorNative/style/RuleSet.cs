using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Style
{
    /// <summary>One selector of one rule, as the cascade sees it.</summary>
    /// <param name="context">
    /// Its shadow-encapsulation context relative to the elements it matches (CSS Cascade 5 §6.1): 0 a shadow tree's rule
    /// reaching out (<c>:host</c>, <c>::slotted()</c>), 1 a rule of the element's own tree, 2 an outer tree's (<c>::part()</c>);
    /// for normal declarations the outer wins, after origin.
    /// </param>
    internal sealed class RuleEntry(Selector selector, CssStyleRule rule, CssOrigin origin, int order, int index, int context = 1)
    {
        public Selector Selector { get; } = selector;
        public CssStyleRule Rule { get; } = rule;
        public CssOrigin Origin { get; } = origin;

        /// <summary>Its place in the rule set, which the matched-properties cache keys on.</summary>
        public int Index { get; } = index;

        /// <summary>Origin, then context, then unlayered over layered, then specificity, then source order across every sheet: the cascade's order for normal declarations.</summary>
        public long Priority { get; } = (long)origin << 55 | (long)context << 53 | (rule.Layered ? 0L : 1L << 52) | (long)selector.Specificity << 22 | (uint)order;

        /// <summary>Whether any declaration is !important: the cascade's important passes skip the rule otherwise.</summary>
        public bool HasImportant { get; } = Array.Exists(rule.Declarations, d => d.Important);

        /// <summary>Whether any declaration sets a custom property, and any a longhand: the cascade's passes skip the rule for what it lacks.</summary>
        public bool HasCustom { get; } = Array.Exists(rule.Declarations, d => d.IsCustom);
        public bool HasLonghands { get; } = Array.Exists(rule.Declarations, d => !d.IsCustom);

        /// <summary>A bit per ancestor atom, hashed into 64 (<see cref="AncestorBit"/>): one AND rejects most selectors before their atoms are counted.</summary>
        public ulong AncestorSignature { get; } = Signature(selector.AncestorAtoms);

        public static ulong AncestorBit(int atom) => 1UL << (int)((uint)(atom * -1640531535) >> 26);

        private static ulong Signature(int[] atoms)
        {
            ulong signature = 0;
            foreach (int atom in atoms)
                signature |= AncestorBit(atom);
            return signature;
        }

        /// <summary>A declaration of the rule needs its parent's non-inherited values (inherit on a non-inherited property), which the cache does not key on.</summary>
        public bool InheritsNonInherited { get; } = Array.Exists(rule.Declarations, d => !d.IsCustom && d.Value.Kind is CssValueKind.Inherit or CssValueKind.Unset
                                                                                       && !CssProperties.IsInherited(d.Property));
    }

    /// <summary>
    /// <see cref="States"/> are tested on an element matching compound <see cref="Compound"/> of <see cref="Selector"/>
    /// (the selector itself or a functional pseudo-class's argument): a change of them on an element that can match that
    /// compound reaches <see cref="Scope"/> around it; where that is siblings, only those <see cref="Siblings"/> names when
    /// it names any.
    /// </summary>
    internal readonly record struct StateTest(Selector Selector, int Compound, ElementState States, Invalidation Scope, SiblingTarget Siblings);

    /// <summary>
    /// The siblings a change reaches through sibling combinators, as a compound they must be able to match (Performance-Plan.md
    /// P20): the one ending the run of sibling combinators towards the subject. <see cref="Self"/>: that compound is the
    /// subject's, so such a sibling restyles alone, else with its subtree. No <see cref="Selector"/>: every sibling in reach.
    /// </summary>
    internal readonly record struct SiblingTarget(Selector Selector, int Compound, bool Self);

    /// <summary>
    /// The state tests bucketed by their compound's most selective key, as <see cref="RuleBuckets"/> buckets rules: a state
    /// change on an element looks only at the tests its id, classes and tag can match, and those with no key.
    /// </summary>
    internal sealed class StateTestBuckets
    {
        private readonly StateTest[][] _byId, _byClass, _byTag;

        public StateTestBuckets(List<StateTest> tests)
        {
            var ids = new Dictionary<int, List<StateTest>>();
            var classes = new Dictionary<int, List<StateTest>>();
            var tags = new Dictionary<int, List<StateTest>>();
            var universal = new List<StateTest>();
            foreach (StateTest test in tests)
            {
                SimpleSelector? key = Selector.KeyOf(test.Selector.Compound(test.Compound));
                Dictionary<int, List<StateTest>> bucket = key?.Kind switch
                {
                    SimpleSelectorKind.Id => ids,
                    SimpleSelectorKind.Class => classes,
                    SimpleSelectorKind.Type => tags,
                    _ => null,
                };
                if (bucket == null)
                    universal.Add(test);
                else if (bucket.TryGetValue(key.Value.Atom, out List<StateTest> list))
                    list.Add(test);
                else
                    bucket[key.Value.Atom] = [test];
            }
            (_byId, _byClass, _byTag, Universal) = (ToArray(ids), ToArray(classes), ToArray(tags), universal.ToArray());
        }

        public StateTest[] Universal { get; }

        public ReadOnlySpan<StateTest> ById(int atom) => Bucket(_byId, atom);
        public ReadOnlySpan<StateTest> ByClass(int atom) => Bucket(_byClass, atom);
        public ReadOnlySpan<StateTest> ByTag(int atom) => Bucket(_byTag, atom);

        private static ReadOnlySpan<StateTest> Bucket(StateTest[][] buckets, int atom) => (uint)atom < (uint)buckets.Length ? buckets[atom] : default;

        private static StateTest[][] ToArray(Dictionary<int, List<StateTest>> buckets)
        {
            int size = 0;
            foreach (int atom in buckets.Keys)
                size = Math.Max(size, atom + 1);
            var result = new StateTest[size][];
            foreach ((int atom, List<StateTest> list) in buckets)
                result[atom] = list.ToArray();
            return result;
        }
    }

    /// <summary>
    /// Rules bucketed by their subject's most selective key (UI-Engine-Plan.md §4.5): arrays indexed by atom for ids,
    /// classes and tags, and a list for the rest. An element looks only in the buckets of its own id, classes and tag.
    /// </summary>
    internal sealed class RuleBuckets
    {
        private static readonly RuleEntry[] None = [];

        private readonly Dictionary<int, List<RuleEntry>> _ids = new Dictionary<int, List<RuleEntry>>();
        private readonly Dictionary<int, List<RuleEntry>> _classes = new Dictionary<int, List<RuleEntry>>();
        private readonly Dictionary<int, List<RuleEntry>> _tags = new Dictionary<int, List<RuleEntry>>();
        private readonly List<RuleEntry> _universal = new List<RuleEntry>();
        private RuleEntry[][] _byId = [], _byClass = [], _byTag = [];

        public RuleEntry[] Universal { get; private set; } = None;

        /// <summary>No rule at all: an element need not look.</summary>
        public bool IsEmpty { get; private set; } = true;

        public void Add(RuleEntry entry)
        {
            SimpleSelector? key = entry.Selector.SubjectKey;
            Dictionary<int, List<RuleEntry>> bucket = key?.Kind switch
            {
                SimpleSelectorKind.Id => _ids,
                SimpleSelectorKind.Class => _classes,
                SimpleSelectorKind.Type => _tags,
                _ => null,
            };
            if (bucket == null)
                _universal.Add(entry);
            else
            {
                if (!bucket.TryGetValue(key.Value.Atom, out List<RuleEntry> list))
                    bucket[key.Value.Atom] = list = new List<RuleEntry>();
                list.Add(entry);
            }
        }

        public void Complete()
        {
            _byId = ToArray(_ids);
            _byClass = ToArray(_classes);
            _byTag = ToArray(_tags);
            Universal = _universal.ToArray();
            IsEmpty = _ids.Count == 0 && _classes.Count == 0 && _tags.Count == 0 && _universal.Count == 0;
        }

        public RuleEntry[] ById(int atom) => Bucket(_byId, atom);
        public RuleEntry[] ByClass(int atom) => Bucket(_byClass, atom);
        public RuleEntry[] ByTag(int atom) => Bucket(_byTag, atom);

        private static RuleEntry[] Bucket(RuleEntry[][] buckets, int atom) => (uint)atom < (uint)buckets.Length ? buckets[atom] ?? None : None;

        private static RuleEntry[][] ToArray(Dictionary<int, List<RuleEntry>> buckets)
        {
            int size = 0;
            foreach (int atom in buckets.Keys)
                size = Math.Max(size, atom + 1);
            var result = new RuleEntry[size][];
            foreach ((int atom, List<RuleEntry> list) in buckets)
                result[atom] = list.ToArray();
            return result;
        }
    }

    /// <summary>
    /// The rules of a set of stylesheets that apply at a viewport size and preferences (their <c>@media</c> matches): the element's own,
    /// its <c>::before</c>'s and its <c>::after</c>'s, each bucketed (<see cref="RuleBuckets"/>); and the invalidation
    /// index of the names and states their selectors test.
    /// </summary>
    internal sealed class RuleSet
    {
        /// <param name="indexBase">Where its entries' indices start: a shadow tree's rules are numbered apart from the document's, as the matched-properties cache keys on them.</param>
        public RuleSet(IReadOnlyList<CssStyleSheet> sheets, float viewportWidth, float viewportHeight, MediaPreferences preferences, int indexBase = 0)
        {
            int entries = indexBase;
            var states = new List<StateTest>();
            var reaches = new List<Css.SiblingReach>();
            Invalidation = new StyleInvalidation();
            int order = 0;
            foreach (CssStyleSheet sheet in sheets)
            {
                foreach (CssStyleRule rule in sheet.Rules)
                {
                    if (rule.Media != null && !rule.Media.Matches(viewportWidth, viewportHeight, preferences))
                    {
                        order++;
                        continue;
                    }
                    foreach (Selector selector in rule.Selectors)
                    {
                        if (selector.PseudoElement is PseudoElement.Slotted or PseudoElement.Part || selector.IsHostSubject)
                        {
                            // Rules reaching across a shadow boundary, matched by the style engine where it crosses it (WE7).
                            if (selector.PseudoElement == PseudoElement.Slotted)
                                Slotted.Add(new RuleEntry(selector, rule, sheet.Origin, order, entries++, context: 0));
                            else if (selector.PseudoElement == PseudoElement.Part)
                                Parts.Add(new RuleEntry(selector, rule, sheet.Origin, order, entries++, context: 2));
                            else if (selector.PseudoElement == PseudoElement.None)
                                Hosts.Add(new RuleEntry(selector, rule, sheet.Origin, order, entries++, context: 0));
                            continue;
                        }
                        var entry = new RuleEntry(selector, rule, sheet.Origin, order, entries++);
                        Invalidation.Add(selector, states);
                        (selector.PseudoElement switch { PseudoElement.Before => Before, PseudoElement.After => After, _ => Elements }).Add(entry);
                        StructuralSelectors |= selector.IsStructural;
                        selector.AddSiblingReaches(reaches);
                    }
                    order++;
                }
            }
            Elements.Complete();
            Before.Complete();
            After.Complete();
            Invalidation.Complete();
            StateTests = new StateTestBuckets(states);
            SiblingReaches = new SiblingReaches(reaches);
        }

        /// <summary>The rules for elements, and those for their <c>::before</c> and <c>::after</c>, matched against the originating element.</summary>
        public RuleBuckets Elements { get; } = new RuleBuckets();
        public RuleBuckets Before { get; } = new RuleBuckets();
        public RuleBuckets After { get; } = new RuleBuckets();

        /// <summary>The <c>:host</c> rules (a shadow tree's, matched on its host), <c>::slotted()</c> rules (on the elements its slots are assigned) and <c>::part()</c> rules (on parts of the shadow trees of the elements they match).</summary>
        public List<RuleEntry> Hosts { get; } = new List<RuleEntry>();
        public List<RuleEntry> Slotted { get; } = new List<RuleEntry>();
        public List<RuleEntry> Parts { get; } = new List<RuleEntry>();

        /// <summary>Every compound that tests an element state: the invalidation index for state changes (Interaction-Plan.md §4.2).</summary>
        public StateTestBuckets StateTests { get; }

        /// <summary>What a class, id or attribute change restyles (Performance-Plan.md P3).</summary>
        public StyleInvalidation Invalidation { get; }

        /// <summary>Some selector tests siblings or children (Document.StructuralSelectors).</summary>
        public bool StructuralSelectors { get; }

        /// <summary>The siblings after and before an inserted or removed element that the selectors can see change.</summary>
        public SiblingReaches SiblingReaches { get; }
    }

    /// <summary>
    /// How far an insertion or removal restyles its siblings (Performance-Plan.md P10), by what a sibling can match
    /// (Tech-Debt S58): every sibling as far as <see cref="AnyAfter"/> and <see cref="AnyBefore"/>, and those with a
    /// <see cref="Keyed"/> key as far as it says. A sibling that gains a key later is restyled by that change itself: the
    /// key is in its compound, which the class or id index (<see cref="StyleInvalidation"/>) restyles it for.
    /// </summary>
    internal sealed class SiblingReaches
    {
        public static readonly SiblingReaches None = new SiblingReaches([]);

        public SiblingReaches(List<SiblingReach> reaches)
        {
            var keyed = new List<KeyedReach>();
            foreach (SiblingReach reach in reaches)
            {
                if (reach.Key is not { } key)
                {
                    (AnyAfter, AnyBefore) = (Math.Max(AnyAfter, reach.After), Math.Max(AnyBefore, reach.Before));
                    continue;
                }
                int at = keyed.FindIndex(k => k.Kind == key.Kind && k.Atom == key.Atom);
                if (at < 0)
                    keyed.Add(new KeyedReach(key.Kind, key.Atom, reach.After, reach.Before));
                else
                    keyed[at] = keyed[at] with { After = Math.Max(keyed[at].After, reach.After), Before = Math.Max(keyed[at].Before, reach.Before) };
                (KeyedAfter, KeyedBefore) = (Math.Max(KeyedAfter, reach.After), Math.Max(KeyedBefore, reach.Before));
            }
            Keyed = keyed.ToArray();
        }

        /// <summary>A key (id, class or tag) and how far siblings with it are reached.</summary>
        public readonly record struct KeyedReach(SimpleSelectorKind Kind, int Atom, int After, int Before)
        {
            public bool Matches(Element element) => Kind switch
            {
                SimpleSelectorKind.Id => element.Id == Atom,
                SimpleSelectorKind.Class => element.HasClass(Atom),
                _ => element.Tag == Atom,
            };
        }

        public int AnyAfter { get; }
        public int AnyBefore { get; }

        /// <summary>The most any key reaches after and before.</summary>
        public int KeyedAfter { get; }
        public int KeyedBefore { get; }

        public KeyedReach[] Keyed { get; }

        /// <summary>Whether <paramref name="sibling"/>, <paramref name="distance"/> elements from the place on the side <paramref name="after"/> says, is reached.</summary>
        public bool Reaches(Element sibling, int distance, bool after)
        {
            if (distance <= (after ? AnyAfter : AnyBefore))
                return true;
            foreach (KeyedReach reach in Keyed)
            {
                if (distance <= (after ? reach.After : reach.Before) && reach.Matches(sibling))
                    return true;
            }
            return false;
        }

        /// <summary>Whether <paramref name="sibling"/> has a key that reaches further than <paramref name="distance"/> on a side named.</summary>
        public bool ReachesBeyond(Element sibling, int distance, bool after, bool before)
        {
            foreach (KeyedReach reach in Keyed)
            {
                if (((after && reach.After > distance) || (before && reach.Before > distance)) && reach.Matches(sibling))
                    return true;
            }
            return false;
        }
    }
}
