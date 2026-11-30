using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Style
{
    /// <summary>One selector of one rule, as the cascade sees it.</summary>
    internal sealed class RuleEntry(Selector selector, CssStyleRule rule, CssOrigin origin, int order, int index)
    {
        public Selector Selector { get; } = selector;
        public CssStyleRule Rule { get; } = rule;
        public CssOrigin Origin { get; } = origin;

        /// <summary>Its place in the rule set, which the matched-properties cache keys on.</summary>
        public int Index { get; } = index;

        /// <summary>Origin, then specificity, then source order across every sheet: the cascade's order for normal declarations.</summary>
        public long Priority { get; } = (long)origin << 52 | (long)selector.Specificity << 22 | (uint)order;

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
    /// compound reaches <see cref="Scope"/> around it.
    /// </summary>
    internal readonly record struct StateTest(Selector Selector, int Compound, ElementState States, Invalidation Scope);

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
    /// The rules of a set of stylesheets that apply at a viewport size (their <c>@media</c> matches): the element's own,
    /// its <c>::before</c>'s and its <c>::after</c>'s, each bucketed (<see cref="RuleBuckets"/>); and the invalidation
    /// index of the names and states their selectors test.
    /// </summary>
    internal sealed class RuleSet
    {
        public RuleSet(IReadOnlyList<CssStyleSheet> sheets, float viewportWidth, float viewportHeight, AtomTable atoms)
        {
            var all = new List<RuleEntry>();
            var states = new List<StateTest>();
            Invalidation = new StyleInvalidation(atoms);
            int order = 0;
            foreach (CssStyleSheet sheet in sheets)
            {
                foreach (CssStyleRule rule in sheet.Rules)
                {
                    if (rule.Media != null && !rule.Media.Matches(viewportWidth, viewportHeight))
                    {
                        order++;
                        continue;
                    }
                    foreach (Selector selector in rule.Selectors)
                    {
                        var entry = new RuleEntry(selector, rule, sheet.Origin, order, all.Count);
                        all.Add(entry);
                        Invalidation.Add(selector, states);
                        (selector.PseudoElement switch { PseudoElement.Before => Before, PseudoElement.After => After, _ => Elements }).Add(entry);
                        StructuralSelectors |= selector.IsStructural;
                        (int after, int before) = selector.SiblingReach;
                        SiblingReach = (Math.Max(SiblingReach.After, after), Math.Max(SiblingReach.Before, before));
                    }
                    order++;
                }
            }
            Elements.Complete();
            Before.Complete();
            After.Complete();
            Invalidation.Complete();
            Entries = all.ToArray();
            StateTests = states.ToArray();
        }

        public RuleEntry[] Entries { get; }

        /// <summary>The rules for elements, and those for their <c>::before</c> and <c>::after</c>, matched against the originating element.</summary>
        public RuleBuckets Elements { get; } = new RuleBuckets();
        public RuleBuckets Before { get; } = new RuleBuckets();
        public RuleBuckets After { get; } = new RuleBuckets();

        /// <summary>Every compound that tests an element state: the invalidation index for state changes (Interaction-Plan.md §4.2).</summary>
        public StateTest[] StateTests { get; }

        /// <summary>What a class, id or attribute change restyles (Performance-Plan.md P3).</summary>
        public StyleInvalidation Invalidation { get; }

        /// <summary>Some selector tests siblings or children (Document.StructuralSelectors).</summary>
        public bool StructuralSelectors { get; }

        /// <summary>The most siblings after and before an inserted or removed element that any selector can see (<see cref="Selector.SiblingReach"/>).</summary>
        public (int After, int Before) SiblingReach { get; }
    }
}
