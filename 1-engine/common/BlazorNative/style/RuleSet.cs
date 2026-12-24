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
    /// <param name="layer">Its cascade layer's rank among its set's (<see cref="LayerOrder"/>): later layers higher, the unlayered rules <paramref name="unlayered"/>, the highest.</param>
    internal sealed class RuleEntry(Selector selector, CssStyleRule rule, CssOrigin origin, int order, int index, int context = 1, int layer = LayerOrder.MaxRank, int unlayered = LayerOrder.MaxRank)
    {
        public Selector Selector { get; } = selector;
        public CssStyleRule Rule { get; } = rule;
        public CssOrigin Origin => (CssOrigin)_origin;

        // Packed (Memory-Plan.md ME8: a sheet's every selector has an entry): the origin, the important passes' layer rank, the flags.
        private readonly byte _origin = (byte)origin, _importantLayer = (byte)(unlayered - layer);
        private readonly Flags _flags = (layer != unlayered ? Flags.Layered : 0)
            | (Array.Exists(rule.Declarations, d => d.Important) ? Flags.HasImportant : 0)
            | (Array.Exists(rule.Declarations, d => d.IsCustom) ? Flags.HasCustom : 0)
            | (Array.Exists(rule.Declarations, d => !d.IsCustom) ? Flags.HasLonghands : 0)
            | (Array.Exists(rule.Declarations, d => !d.IsCustom && d.Value.Kind is CssValueKind.Inherit or CssValueKind.Unset && !CssProperties.IsInherited(d.Property)) ? Flags.InheritsNonInherited : 0);

        [Flags]
        private enum Flags : byte
        {
            Layered = 1,
            HasImportant = 2,
            HasCustom = 4,
            HasLonghands = 8,
            InheritsNonInherited = 16,
        }

        /// <summary>Its place in the rule set, which the matched-properties cache keys on.</summary>
        public int Index { get; } = index;

        /// <summary>Origin, then context, then cascade layer, then specificity, then source order across every sheet: the cascade's order for normal declarations.</summary>
        public long Priority { get; } = (long)origin << 61 | (long)context << 59 | (long)layer << 52 | (long)selector.Specificity << 22 | (uint)order;

        /// <summary>The same with the layers reversed, the unlayered rules lowest: the order of important declarations (CSS Cascade 5 §6.4).</summary>
        public long ImportantPriority => (Priority & ~(0x7FL << 52)) | (long)_importantLayer << 52;

        public bool Layered => (_flags & Flags.Layered) != 0;

        /// <summary>Whether any declaration is !important: the cascade's important passes skip the rule otherwise.</summary>
        public bool HasImportant => (_flags & Flags.HasImportant) != 0;

        /// <summary>Whether any declaration sets a custom property, and any a longhand: the cascade's passes skip the rule for what it lacks.</summary>
        public bool HasCustom => (_flags & Flags.HasCustom) != 0;
        public bool HasLonghands => (_flags & Flags.HasLonghands) != 0;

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
        public bool InheritsNonInherited => (_flags & Flags.InheritsNonInherited) != 0;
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

        // What Add fills; null once Complete made the arrays of it (Memory-Plan.md ME10).
        private Dictionary<int, List<RuleEntry>> _ids = new Dictionary<int, List<RuleEntry>>();
        private Dictionary<int, List<RuleEntry>> _classes = new Dictionary<int, List<RuleEntry>>();
        private Dictionary<int, List<RuleEntry>> _tags = new Dictionary<int, List<RuleEntry>>();
        private List<RuleEntry> _universal = new List<RuleEntry>();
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

        /// <summary>Freezes the buckets into arrays by atom; nothing is added after.</summary>
        public void Complete()
        {
            _byId = ToArray(_ids);
            _byClass = ToArray(_classes);
            _byTag = ToArray(_tags);
            Universal = _universal.ToArray();
            IsEmpty = _ids.Count == 0 && _classes.Count == 0 && _tags.Count == 0 && _universal.Count == 0;
            (_ids, _classes, _tags, _universal) = (null, null, null, null);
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
    /// The cascade layers of a set of sheets ranked (CSS Cascade 5 §6.4, Web-Pages-Plan.md WE15): in the order their names
    /// are first declared across the sheets, a layer's sublayers before its own rules, the unlayered rules last and highest.
    /// </summary>
    internal sealed class LayerOrder
    {
        /// <summary>The most ranks a set has: past it, later layers share the last rank below the unlayered rules (Tech-Debt E31).</summary>
        public const int MaxRank = 127;

        private sealed class Node
        {
            public readonly List<Node> Children = new List<Node>();
            public readonly Dictionary<string, Node> ByName = new Dictionary<string, Node>(StringComparer.Ordinal);
            public int Rank;
        }

        private readonly Dictionary<CssStyleSheet, int[]> _ranks = new Dictionary<CssStyleSheet, int[]>();

        public LayerOrder(IReadOnlyList<CssStyleSheet> sheets)
        {
            var root = new Node();
            var nodes = new Dictionary<CssStyleSheet, Node[]>();
            foreach (CssStyleSheet sheet in sheets)
            {
                if (sheet.Layers.Length == 0)
                    continue;
                var mine = new Node[sheet.Layers.Length];
                for (int i = 0; i < mine.Length; i++)
                {
                    Node node = root;
                    foreach (string part in sheet.Layers[i].Split('.'))
                    {
                        if (!node.ByName.TryGetValue(part, out Node child))
                        {
                            node.ByName[part] = child = new Node();
                            node.Children.Add(child);
                        }
                        node = child;
                    }
                    mine[i] = node;
                }
                nodes[sheet] = mine;
            }
            int next = 0;
            void Number(Node node)
            {
                foreach (Node child in node.Children)
                    Number(child);
                node.Rank = Math.Min(next++, MaxRank - 1);
            }
            foreach (Node child in root.Children)
                Number(child);
            Unlayered = root.Children.Count == 0 ? MaxRank : Math.Min(next, MaxRank);
            foreach ((CssStyleSheet sheet, Node[] mine) in nodes)
                _ranks[sheet] = Array.ConvertAll(mine, n => n.Rank);
        }

        /// <summary>The unlayered rules' rank, above every layer's.</summary>
        public int Unlayered { get; }

        public int RankOf(CssStyleSheet sheet, CssStyleRule rule) => rule.Layer < 0 ? Unlayered : _ranks[sheet][rule.Layer];
    }

    /// <summary>
    /// The rules of a set of stylesheets that apply at a viewport size and preferences (their <c>@media</c> matches): the element's own,
    /// its <c>::before</c>'s and its <c>::after</c>'s, each bucketed (<see cref="RuleBuckets"/>); and the invalidation
    /// index of the names and states their selectors test.
    /// </summary>
    internal sealed class RuleSet
    {
        /// <summary>
        /// Each sheet's last place in <paramref name="sheets"/>; null when none comes twice. A sheet a page links twice is one
        /// object (DocumentSheets), and its rules at an earlier place lose to the same rules at the later one in every
        /// comparison (same origin, layer and specificity, later order), so only the last place is indexed. Layers keep the
        /// order of their first appearance (<see cref="LayerOrder"/> sees every place).
        /// </summary>
        private static Dictionary<CssStyleSheet, int> LastPlaces(IReadOnlyList<CssStyleSheet> sheets)
        {
            Dictionary<CssStyleSheet, int> last = null;
            for (int i = 0; i < sheets.Count; i++)
            {
                for (int j = 0; j < i; j++)
                {
                    if (sheets[j] == sheets[i])
                    {
                        last ??= new Dictionary<CssStyleSheet, int>(ReferenceEqualityComparer.Instance);
                        break;
                    }
                }
            }
            if (last != null)
            {
                for (int i = 0; i < sheets.Count; i++)
                    last[sheets[i]] = i;
            }
            return last;
        }

        /// <param name="indexBase">Where its entries' indices start: a shadow tree's rules are numbered apart from the document's, as the matched-properties cache keys on them.</param>
        public RuleSet(IReadOnlyList<CssStyleSheet> sheets, float viewportWidth, float viewportHeight, MediaPreferences preferences, int indexBase = 0)
        {
            int entries = indexBase;
            var layers = new LayerOrder(sheets);
            int unlayered = layers.Unlayered;
            var states = new List<StateTest>();
            var reaches = new List<Css.SiblingReach>();
            Invalidation = new StyleInvalidation();
            int order = 0;
            Dictionary<CssStyleSheet, int> last = LastPlaces(sheets);
            for (int place = 0; place < sheets.Count; place++)
            {
                CssStyleSheet sheet = sheets[place];
                if (last != null && last[sheet] != place)
                {
                    order += sheet.Rules.Length;                    // a later place of the same sheet wins wherever this one would (Memory-Plan.md ME8)
                    continue;
                }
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
                                Slotted.Add(new RuleEntry(selector, rule, sheet.Origin, order, entries++, context: 0, layers.RankOf(sheet, rule), unlayered));
                            else if (selector.PseudoElement == PseudoElement.Part)
                                Parts.Add(new RuleEntry(selector, rule, sheet.Origin, order, entries++, context: 2, layers.RankOf(sheet, rule), unlayered));
                            else if (selector.PseudoElement == PseudoElement.None)
                                Hosts.Add(new RuleEntry(selector, rule, sheet.Origin, order, entries++, context: 0, layers.RankOf(sheet, rule), unlayered));
                            continue;
                        }
                        var entry = new RuleEntry(selector, rule, sheet.Origin, order, entries++, layer: layers.RankOf(sheet, rule), unlayered: unlayered);
                        Invalidation.Add(selector, states);
                        (selector.PseudoElement switch { PseudoElement.Before => Before, PseudoElement.After => After, _ => Elements }).Add(entry);
                        StructuralSelectors |= selector.IsStructural;
                        UsesHas(selector);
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

        /// <summary>Whether a selector uses <c>:has()</c> (Web-Pages-Plan.md WE17), and with a sibling combinator.</summary>
        public bool HasSelectors { get; private set; }
        public bool HasSiblingSelectors { get; private set; }

        private void UsesHas(Selector selector)
        {
            for (int c = 0; c < selector.CompoundCount; c++)
            {
                foreach (SimpleSelector simple in selector.Compound(c))
                {
                    if (simple.Kind == SimpleSelectorKind.Has)
                    {
                        HasSelectors = true;
                        HasSiblingSelectors |= simple.Value.Contains('+') || simple.Value.Contains('~');
                    }
                    foreach (Selector argument in simple.Arguments ?? [])
                        UsesHas(argument);
                }
            }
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
