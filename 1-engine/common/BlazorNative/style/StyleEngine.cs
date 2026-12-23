using System;
using System.Collections.Generic;
using System.Text;
using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Style
{
    /// <summary>
    /// Computes elements' styles (UI-Engine-Plan.md §4.5): rules found through buckets and an ancestor filter, matched
    /// right to left, cascaded by origin, importance, specificity and order; values computed (lengths to px, colours
    /// resolved, var() substituted); groups shared with the parent's or the initial ones; equal inputs share one style
    /// through a cache of matched properties.
    /// </summary>
    /// <remarks>Runs on the UI thread (§3.2). A pass styles what the dirty flags reach (<see cref="Style"/>), and clears them.</remarks>
    public sealed class StyleEngine
    {
        private const int CacheCapacity = 512;

        /// <summary>
        /// The most the matched-properties cache grows to: room for the few thousand styles that elements sharing style
        /// attributes by text make (Performance-Plan.md §8, P21: UiDemo's arrows turn by 3,601 texts).
        /// </summary>
        private const int MaxMatchedPropertiesCapacity = 8192;

        /// <summary>Style attribute blocks by text in each of the two generations (Performance-Plan.md §8, P21).</summary>
        private const int AttributeBlockCapacity = 4096;

        private readonly AtomTable _atoms;
        private readonly IReadOnlyList<CssStyleSheet> _sheets;
        private RuleSet _rules;
        private bool[] _mediaMatched;               // each sheet's @media in turn, at the viewport _rules was built for
        private readonly Diagnostics _diagnostics;
        private readonly CssValue[] _initial = new CssValue[CssProperties.Count];
        private readonly CssValue[] _initialComputed = new CssValue[CssProperties.Count];
        private readonly StyleGroup[] _initialGroups = new StyleGroup[CssProperties.GroupCount];
        private readonly Dictionary<(UnresolvedValue, string, CssProperty, bool), CssValue> _substituted = new Dictionary<(UnresolvedValue, string, CssProperty, bool), CssValue>();
        private readonly Dictionary<SubstitutionKey, CssValue> _resolved = new Dictionary<SubstitutionKey, CssValue>();
        /// <summary>The used colour scheme of the element whose values are being computed is dark (<see cref="UsedSchemeIsDark"/>).</summary>
        private bool _dark;
        private readonly Dictionary<string, CalcResult?> _operands = new Dictionary<string, CalcResult?>(StringComparer.Ordinal);
        private CalcResult[] _slotValues = new CalcResult[16];
        private string[] _slotTexts = new string[16];       // what each slot's value was read from: elements in a row share most texts
        private CssValue[] _holeValues = new CssValue[4];
        private int _substitutions;                 // var() substitutions so far: whether a style read its custom properties
        private int _declaredGroups;                // a bit per CssGroup the cascade gave a value

        /// <summary>Groups all of whose properties inherit, and groups none of whose do; the rest are mixed.</summary>
        private static readonly int InheritedGroups = GroupsWhere(inherited: true), NonInheritedGroups = GroupsWhere(inherited: false);
        private static readonly int AllGroups = (1 << CssProperties.GroupCount) - 1;

        // Scratch for one element at a time.
        private readonly List<RuleEntry> _matched = new List<RuleEntry>();
        private readonly CssValue[] _declared = new CssValue[CssProperties.Count];
        private readonly byte[] _declaredState = new byte[CssProperties.Count];      // 0 none, 1 normal, 2 important
        private readonly CssValue[] _computed = new CssValue[CssProperties.Count];
        private readonly CompactValue[][] _groupScratch = Scratch();
        private readonly object[][] _objectScratch = ObjectScratch();
        private readonly StyleGroup[] _groups = new StyleGroup[CssProperties.GroupCount];
        private int[] _customNames = new int[16];
        private string[] _customValues = new string[16];
        private int _customCount;
        private ComputedStyle _sibling;            // the previous sibling's style while an element's groups are shared
        private int[] _ancestorCounts = new int[256];

        // The ancestor atoms' signature: how many ancestor atoms hash to each of 64 bits, and the bits with any.
        private readonly int[] _signatureCounts = new int[64];
        private ulong _ancestorSignature;

        // Sized to its capacity, so an insert never grows it: what a restyle allocates must not depend on how many entries
        // the document's other elements put in before (Tech-Debt S104: a growth from 89 to 197 entries, 15 KB, fell in
        // whichever restyle first passed 89).
        private readonly Dictionary<CacheKey, (ComputedStyle Style, CustomProperties Custom)> _cache = new Dictionary<CacheKey, (ComputedStyle, CustomProperties)>(CacheCapacity);
        private int _cacheCapacity = CacheCapacity;
        private int _hitsSinceClear;
        private int[] _keyScratch = new int[16];
        private int[] _keyArena = new int[4096];    // the cached keys' rule indices, from the start until the cache is cleared
        private int _keyArenaUsed;

        // Parsed style attributes by text, immutable and shared by every element with that text; when the newer generation
        // is full it becomes the older and the older is dropped, and a hit in the older moves the text to the newer.
        private Dictionary<string, CssDeclaration[]> _attributeBlocks = new Dictionary<string, CssDeclaration[]>(StringComparer.Ordinal);
        private Dictionary<string, CssDeclaration[]> _olderAttributeBlocks = new Dictionary<string, CssDeclaration[]>(StringComparer.Ordinal);
        private bool _attributesUseViewportUnits;
        private float _rootFontSize = DefaultFontSize;
        private float _mediumFontSize = DefaultFontSize;   // the initial font size in device px: the root's parent's, and rem at the root
        private readonly ZoomedValues _zoomed = new ZoomedValues();

        /// <summary>The initial font size (medium), in CSS px.</summary>
        private const float DefaultFontSize = 16;

        public StyleEngine(AtomTable atoms, IReadOnlyList<CssStyleSheet> sheets, float viewportWidth, float viewportHeight, Diagnostics diagnostics)
        {
            _atoms = atoms;
            _sheets = sheets;
            _diagnostics = diagnostics;
            ViewportWidth = viewportWidth;
            ViewportHeight = viewportHeight;
            _rules = NewRules();
            _mediaMatched = MediaMatched();
            for (int i = 0; i < CssProperties.Count; i++)
            {
                var property = (CssProperty)i;
                (CssSyntax initial, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations(
                    CssProperties.Name(property) + ": " + CssProperties.InitialText(property), "(initial values)", diagnostics);
                var parser = new CssValueParser(initial, atoms);
                if (!parser.ParseLonghand(property, declarations[0].ValueStart, declarations[0].ValueEnd, out _initial[i]))
                    throw new InvalidOperationException($"the initial value of {CssProperties.Name(property)} does not parse: {parser.Error}");
            }
            ComputeInitials();
        }

        /// <summary>
        /// Initial values need no context but the zoom (none is relative), so they and the groups of them are computed once
        /// for each device pixel ratio.
        /// </summary>
        private void ComputeInitials()
        {
            var context = new ValueContext(_mediumFontSize, _mediumFontSize, ViewportWidth, ViewportHeight, DeviceScale, _zoomed);
            for (int i = 0; i < CssProperties.Count; i++)
                _initialComputed[i] = ValueComputer.Compute((CssProperty)i, _initial[i], context, null);
            _initialComputed[(int)CssProperty.FontSize] = CssValue.Length(ValueComputer.FontSize(_initial[(int)CssProperty.FontSize], _mediumFontSize, context), CssUnit.Px);
            Array.Copy(_initialComputed, _computed, _computed.Length);
            ValueComputer.Adjust(_computed, flexItem: false, isRoot: false, AllGroups);
            for (int g = 0; g < _initialGroups.Length; g++)
                _initialGroups[g] = NewGroup(g, GroupValues(g));
        }

        private static int GroupsWhere(bool inherited)
        {
            int groups = 0;
            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                bool all = true;
                foreach (CssProperty property in CssProperties.PropertiesOf((CssGroup)g))
                    all &= CssProperties.IsInherited(property) == inherited;
                if (all)
                    groups |= 1 << g;
            }
            return groups;
        }

        /// <summary>The viewport in device px: what viewport units resolve against.</summary>
        public float ViewportWidth { get; private set; }
        public float ViewportHeight { get; private set; }

        /// <summary>
        /// The device pixel ratio: device px per CSS px, the zoom every absolute length is computed at (HiDPI-Plan.md §3.1 C).
        /// Computed values, and so layout, paint and the renderer, are in device px; <c>@media</c> sees the viewport in CSS px.
        /// </summary>
        public float DeviceScale { get; private set; } = 1;

        private float CssViewportWidth => ViewportWidth / DeviceScale;
        private float CssViewportHeight => ViewportHeight / DeviceScale;

        /// <summary>
        /// A new device pixel ratio: the initial values, the rules for the viewport in CSS px, and the whole document's styles
        /// are computed again, as for a new font; the viewport stays in device px. Not a per-frame path: a window changes
        /// outputs, or the desktop's scale changes.
        /// </summary>
        public void SetDeviceScale(float ratio, Document document)
        {
            if (!(ratio > 0) || float.IsInfinity(ratio))
                throw new ArgumentOutOfRangeException(nameof(ratio), ratio, "a device pixel ratio is positive and finite");
            if (ratio == DeviceScale)
                return;
            DeviceScale = ratio;
            _mediumFontSize = DefaultFontSize * ratio;
            ComputeInitials();
            _rules = NewRules();
            _mediaMatched = MediaMatched();
            _keyframesFlipped = KeyframesInMedia();
            Attach(document);
            ClearCache();
            document.DocumentElement?.MarkDirty(NodeFlags.StyleDirty);
        }

        /// <summary>Rejects selectors whose ancestors cannot match before matching them (§4.5); off only to show it changes nothing.</summary>
        public bool UseAncestorFilter { get; set; } = true;

        /// <summary>Shares one style between elements with the same matched rules and inherited values; off only to show it changes nothing.</summary>
        public bool UseMatchedPropertiesCache { get; set; } = true;

        /// <summary>
        /// Parses a style attribute's text once and shares the declarations with every element given the same text, and
        /// lets elements holding such shared declarations into the matched-properties cache, keyed by the declarations'
        /// identity (Performance-Plan.md P21). Off, each element parses its own and stays out of the cache, as before; for
        /// A/B measurements and tests.
        /// </summary>
        public bool UseStyleAttributeCache { get; set; } = true;

        /// <summary>
        /// Evaluates a declaration whose var()s all sit inside math functions from a template compiled once, reading the
        /// custom properties as numbers, px lengths and angles without text (Performance-Plan.md P19, <see cref="VarTemplate"/>).
        /// Off, every var() is substituted as text and parsed, as before; for A/B measurements and tests.
        /// </summary>
        public bool UseTypedSubstitution { get; set; } = true;

        /// <summary>
        /// Restyles only what a change can reach (Performance-Plan.md P3): an element alone where its change is tested on
        /// the subject, its children only when what they take from it changed, and nothing for an attribute no selector
        /// tests. Off, a change restyles its element's whole subtree, as before; for A/B measurements and tests.
        /// </summary>
        public bool UseNarrowInvalidation { get; set; } = true;

        /// <summary>
        /// Sibling combinators by state (Performance-Plan.md P20): a <c>~</c> whose left compound needs a hover, active or
        /// focus state is matched against the few elements in one (<c>Document.InTransientState</c>), and a state change
        /// reached through sibling combinators restyles only the siblings that can match the compound it reaches
        /// (<see cref="SiblingTarget"/>). Off, every earlier sibling is tried and every sibling in reach restyled, as before;
        /// for A/B measurements and tests.
        /// </summary>
        public bool UseSiblingsByState { get; set; } = true;

        /// <summary>
        /// Sibling scans kept for a pass (Tech-Debt S56, <c>Css.SiblingScans</c>): a <c>~</c>'s left compound and an nth's
        /// <c>of S</c> are matched against each child of a parent once a pass, not once for every later child. Off, every
        /// element walks its siblings, as before; for A/B measurements and tests.
        /// </summary>
        public bool UseSiblingScans { get; set; } = true;

        /// <summary>
        /// Keeps the elements whose restyle or animation frame changed only their transform (<see cref="StyleChange.Transform"/>)
        /// in <see cref="TransformsChanged"/>, unmarked, for a view that rewrites their matrices without painting
        /// (Performance-Plan.md P18). Off, they are marked for paint as any paint-only change is.
        /// </summary>
        public bool KeepsTransformChanges
        {
            get => _keepsTransformChanges;
            set
            {
                _keepsTransformChanges = value;
                if (value)
                    return;
                foreach (Element element in TransformsChanged)
                    element.MarkDirty(NodeFlags.PaintDirty);
                ClearTransformChanges();
            }
        }

        private bool _keepsTransformChanges;

        /// <summary>
        /// The elements kept by <see cref="KeepsTransformChanges"/>, each flagged <see cref="NodeFlags.TransformChanged"/> and
        /// here once, until their consumer clears them (<see cref="ClearTransformChanges"/>).
        /// </summary>
        /// <remarks>An element whose flags were reset meanwhile (inserted again) may be here twice.</remarks>
        internal List<Element> TransformsChanged { get; } = new List<Element>();

        /// <summary>An element's transform alone changed: kept, or marked for paint.</summary>
        internal void TransformChanged(Element element)
        {
            if (!_keepsTransformChanges)
                element.MarkDirty(NodeFlags.PaintDirty);
            else if ((element.Flags & NodeFlags.TransformChanged) == 0)
            {
                element.Flags |= NodeFlags.TransformChanged;
                TransformsChanged.Add(element);
            }
        }

        internal void ClearTransformChanges()
        {
            foreach (Element element in TransformsChanged)
                element.Flags &= ~NodeFlags.TransformChanged;
            TransformsChanged.Clear();
        }

        public int ElementsStyled { get; private set; }
        public int SelectorsMatched { get; private set; }
        public int SelectorsRejectedByFilter { get; private set; }
        public int CacheHits { get; private set; }

        /// <summary>var() substitutions made from a compiled template, without text (<see cref="UseTypedSubstitution"/>).</summary>
        public int TypedSubstitutions { get; private set; }

        /// <summary>Style attributes whose new text was already parsed, so they took its declarations (<see cref="UseStyleAttributeCache"/>).</summary>
        public int StyleAttributesShared { get; private set; }

        /// <summary>Restyled elements whose style changed, each passed to <see cref="Restyled"/>; 0 without <see cref="PerformanceDiagnostics"/>.</summary>
        public int ElementsChanged { get; private set; }

        /// <summary>What <see cref="Restyled"/> (the animator) allocated on this thread, in bytes, over every call (Performance-Plan.md P0); 0 without <see cref="PerformanceDiagnostics"/>.</summary>
        public long RestyledBytes { get; private set; }

        private PhaseCost _matching, _attributeParsing, _cascade, _custom, _values, _substitution;

        /// <summary>Each phase's time and bytes since the engine started (Performance-Plan.md P17); all 0 without <see cref="PerformanceDiagnostics"/>.</summary>
        public StylePhases Phases => new StylePhases(_matching, _attributeParsing, _cascade, _custom, _values, _substitution);

        /// <summary>
        /// A new viewport, in device px. The rules come anew when an <c>@media</c> starts or stops matching; then, or when a sheet or a
        /// style attribute has a viewport unit anywhere, every cached style goes and the whole document is restyled.
        /// Otherwise no style depends on the size, and nothing is restyled (Performance-Plan.md P2).
        /// </summary>
        public void SetViewport(float width, float height, Document document)
        {
            ViewportWidth = width;
            ViewportHeight = height;
            bool flipped = MediaFlipped();
            if (flipped)
            {
                _rules = NewRules();
                _mediaMatched = MediaMatched();
                _keyframesFlipped = KeyframesInMedia();
                Attach(document);
            }
            if (!flipped && !UsesViewportUnits())
                return;
            ClearCache();
            if (document.DocumentElement != null)
                document.DocumentElement.MarkDirty(NodeFlags.StyleDirty);
        }

        /// <summary>
        /// The list of sheets the engine was made with changed (a stylesheet added to the document or taken out of it,
        /// Hosting-Model-Plan.md HM3): the rules come anew and the whole document is restyled. Not a per-frame path.
        /// </summary>
        public void SheetsChanged(Document document)
        {
            _rules = NewRules();
            _mediaMatched = MediaMatched();
            _keyframesFlipped = KeyframesInMedia();
            Attach(document);
            ClearCache();
            document.DocumentElement?.MarkDirty(NodeFlags.StyleDirty);
        }

        /// <summary>What the user-preference media features see (<see cref="SetPreferences"/>); the default until set.</summary>
        public MediaPreferences Preferences { get; private set; }

        /// <summary>
        /// New user preferences (Mirror-Plan.md N3). Nothing happens unless an <c>@media</c> starts or stops matching; then the
        /// rules come anew, and only the elements a rule under such an <c>@media</c> matches (for itself or a pseudo-element)
        /// are restyled, with the children their new styles reach, and those naming an animation when <c>@keyframes</c> under
        /// one flipped. Not a per-frame path: it walks the document once.
        /// </summary>
        public void SetPreferences(MediaPreferences preferences, Document document)
        {
            MediaPreferences old = Preferences;
            if (preferences == old)
                return;
            Preferences = preferences;
            if (preferences.ColorScheme != old.ColorScheme && MarkSchemeChoosers(document))
                ClearCache();                           // its styles chose light-dark() colours by the old preference
            if (!MediaFlipped())
                return;
            _rules = NewRules();
            _mediaMatched = MediaMatched();
            Attach(document);
            ClearCache();                               // its keys are places in the rule set, which moved
            MarkFlipped(document, old);
        }

        private RuleSet NewRules()
        {
            _shadowRules.Clear();
            return new RuleSet(_sheets, CssViewportWidth, CssViewportHeight, Preferences);
        }

        // ---- shadow trees (Web-Pages-Plan.md WE7)

        /// <summary>Each shadow root's rules: the user agent's sheets and the root's own, built for the sheets' version.</summary>
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ShadowRoot, Tuple<int, RuleSet>> _shadowRules = new System.Runtime.CompilerServices.ConditionalWeakTable<ShadowRoot, Tuple<int, RuleSet>>();
        private int _shadowIndexBase = 1 << 20;

        /// <summary>The rules of the tree whose root is <paramref name="scope"/>: the document's, or a shadow root's.</summary>
        private RuleSet RulesOf(ParentNode scope)
        {
            if (scope is not ShadowRoot root)
                return _rules;
            if (_shadowRules.TryGetValue(root, out Tuple<int, RuleSet> built) && built.Item1 == root.SheetsVersion)
                return built.Item2;
            var sheets = new List<CssStyleSheet>();
            foreach (CssStyleSheet sheet in _sheets)
            {
                if (sheet.Origin == CssOrigin.UserAgent)
                    sheets.Add(sheet);
            }
            sheets.AddRange(root.StyleSheets);
            var rules = new RuleSet(sheets, CssViewportWidth, CssViewportHeight, Preferences, _shadowIndexBase);
            _shadowIndexBase += 1 << 20;
            _shadowRules.AddOrUpdate(root, Tuple.Create(root.SheetsVersion, rules));
            return rules;
        }

        /// <summary>The root of the tree <paramref name="node"/> is in: the document or a shadow root.</summary>
        private static ParentNode ScopeOf(Node node)
        {
            while (node.Parent != null)
                node = node.Parent;
            return node as ParentNode;
        }

        /// <summary>The rules of the tree of the element being styled; the document's outside shadow trees.</summary>
        private RuleSet _scope;
        private ParentNode _scopeRoot;

        /// <summary>
        /// The matches crossing a shadow boundary (CSS Scoping 1 §3.2, CSS Shadow Parts 1): a host's own shadow tree's
        /// <c>:host</c> rules, a slotted element's slot's tree's <c>::slotted()</c> rules, and a part's outer tree's
        /// <c>::part()</c> rules.
        /// </summary>
        private void MatchAcrossShadows(Element element)
        {
            if (element.ShadowRoot is { } own)
            {
                foreach (RuleEntry entry in RulesOf(own).Hosts)
                {
                    if (entry.Selector.MatchesHost(element))
                        _matched.Add(entry);
                }
            }
            if (element.Parent is Element { ShadowRoot: { } slotting } && slotting.SlotOf(element) is { } slot)
            {
                foreach (RuleEntry entry in RulesOf(slotting).Slotted)
                {
                    if (AnyMatches(entry.Selector.Slotted, element) && entry.Selector.Matches(slot))
                        _matched.Add(entry);
                }
            }
            if (_scopeRoot is ShadowRoot inside && element.GetAttribute(element.Document.Atoms.Find("part")) is { Length: > 0 } parts)
            {
                foreach (RuleEntry entry in RulesOf(ScopeOf(inside.Host)).Parts)
                {
                    if (Array.IndexOf(parts.Split((char[])[' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries), entry.Selector.Part) >= 0
                        && entry.Selector.Matches(inside.Host))
                        _matched.Add(entry);
                }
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

        /// <summary>
        /// Restyles, with their subtrees, the elements whose <c>color-scheme</c> lists both light and dark, as the person's
        /// preference chooses their used scheme and so their <c>light-dark()</c> colours and their descendants'; false when
        /// there is none.
        /// </summary>
        private static bool MarkSchemeChoosers(Document document)
        {
            const int Both = CssValueParser.SchemeLight | CssValueParser.SchemeDark;
            bool any = false;
            for (Element element = document.DocumentElement; element != null; element = NextInTree(element))
            {
                if (element.Style != null && ((int)element.Style[CssProperty.ColorScheme].Number & Both) == Both
                    && (element.Parent is not Element parent || parent.Style == null || ((int)parent.Style[CssProperty.ColorScheme].Number & Both) != Both))
                {
                    element.MarkDirty(NodeFlags.StyleDirty);
                    any = true;
                }
            }
            return any;
        }

        /// <summary>Marks what the rules and keyframes whose <c>@media</c> matched at <paramref name="old"/> and no longer do, or the reverse, reach.</summary>
        private void MarkFlipped(Document document, MediaPreferences old)
        {
            var flipped = new RuleBuckets();
            bool keyframes = false;
            foreach (CssStyleSheet sheet in _sheets)
            {
                foreach (CssStyleRule rule in sheet.Rules)
                {
                    if (rule.Media != null && Flipped(rule.Media, old))
                    {
                        foreach (Selector selector in rule.Selectors)
                            flipped.Add(new RuleEntry(selector, rule, sheet.Origin, 0, 0));
                    }
                }
                foreach (Keyframes k in sheet.Keyframes)
                    keyframes |= k.Media != null && Flipped(k.Media, old);
            }
            flipped.Complete();
            _keyframesFlipped |= keyframes;
            if (flipped.IsEmpty && !keyframes)
                return;
            for (Element element = document.DocumentElement; element != null; element = NextInTree(element))
            {
                if (MatchesAny(flipped, element) || (keyframes && element.Style != null && NamesAnimation(element.Style)))
                    element.MarkDirty(NodeFlags.SelfStyleDirty);
            }
        }

        private bool Flipped(CssMedia media, MediaPreferences old)
            => media.Matches(CssViewportWidth, CssViewportHeight, old) != media.Matches(CssViewportWidth, CssViewportHeight, Preferences);

        private static bool MatchesAny(RuleBuckets rules, Element element)
        {
            if (element.Id != AtomTable.None && MatchesAny(rules.ById(element.Id), element))
                return true;
            foreach (int atom in element.Classes)
            {
                if (MatchesAny(rules.ByClass(atom), element))
                    return true;
            }
            return MatchesAny(rules.ByTag(element.Tag), element) || MatchesAny(rules.Universal, element);
        }

        private static bool MatchesAny(RuleEntry[] entries, Element element)
        {
            foreach (RuleEntry entry in entries)
            {
                if (entry.Selector.Matches(element))
                    return true;
            }
            return false;
        }

        /// <summary>The element after <paramref name="element"/> in tree order, elements only; null after the last.</summary>
        private static Element NextInTree(Element element)
        {
            if (element.FirstElementChild is { } child)
                return child;
            for (; element != null; element = element.Parent as Element)
            {
                if (element.NextElementSibling is { } next)
                    return next;
            }
            return null;
        }

        /// <summary>Empties the shared-style cache and marks the whole document for restyle (a bench's pass without hits).</summary>
        public void RestyleAll(Document document)
        {
            ClearCache();
            document.DocumentElement?.MarkDirty(NodeFlags.StyleDirty);
        }

        private bool UsesViewportUnits()
        {
            if (_attributesUseViewportUnits)
                return true;
            foreach (CssStyleSheet sheet in _sheets)
            {
                if (sheet.UsesViewportUnits)
                    return true;
            }
            return false;
        }

        private bool MediaFlipped()
        {
            int i = 0;
            foreach (CssStyleSheet sheet in _sheets)
            {
                foreach (CssMedia media in sheet.Media)
                {
                    if (i >= _mediaMatched.Length || media.Matches(CssViewportWidth, CssViewportHeight, Preferences) != _mediaMatched[i])
                        return true;
                    i++;
                }
            }
            return i != _mediaMatched.Length;
        }

        private void ClearCache()
        {
            _cache.Clear();
            _keyArenaUsed = 0;
            _hitsSinceClear = 0;
        }

        /// <summary>
        /// The rules were made anew and some <c>@keyframes</c> sit in an <c>@media</c>: until the next pass ends, every element
        /// naming an animation goes to <see cref="Restyled"/>, its style changed or not, so the animator finds the keyframes
        /// the viewport now gives it.
        /// </summary>
        private bool _keyframesFlipped;

        private bool KeyframesInMedia()
        {
            foreach (CssStyleSheet sheet in _sheets)
            {
                foreach (Keyframes keyframes in sheet.Keyframes)
                {
                    if (keyframes.Media != null)
                        return true;
                }
            }
            return false;
        }

        private static bool NamesAnimation(ComputedStyle style)
        {
            foreach (CssValue name in ((ValueList)style[CssProperty.AnimationName].Data).Items)
            {
                if (!name.IsKeyword(CssKeywords.None))
                    return true;
            }
            return false;
        }

        private bool[] MediaMatched()
        {
            var matched = new List<bool>();
            foreach (CssStyleSheet sheet in _sheets)
            {
                foreach (CssMedia media in sheet.Media)
                    matched.Add(media.Matches(CssViewportWidth, CssViewportHeight, Preferences));
            }
            return matched.ToArray();
        }

        /// <summary>
        /// <paramref name="changed"/> states of <paramref name="element"/> were set or cleared: marks for restyle only what a
        /// selector testing them can now match or stop matching (Interaction-Plan.md §4.2, Performance-Plan.md P3). A state
        /// tested in the subject restyles the element alone; in an ancestor position, its subtree; in a sibling position,
        /// the siblings after it; inside an argument that relates other elements, the subtree and the siblings.
        /// </summary>
        public void StateChanged(Element element, ElementState changed)
        {
            element.HasMayChange();
            // A shadow tree's rules are not in the document's state index: an element they may reach restyles (Tech-Debt: a scoped index).
            if (element.Document.HasShadowRoots && (element.ShadowRoot != null || ScopeOf(element) is ShadowRoot || element.Parent is Element { ShadowRoot: not null }))
                element.MarkDirty(NodeFlags.StyleDirty);
            StateTestBuckets tests = _rules.StateTests;
            StateChanged(element, changed, tests.Universal);
            if (element.Id != AtomTable.None)
                StateChanged(element, changed, tests.ById(element.Id));
            foreach (int atom in element.Classes)
                StateChanged(element, changed, tests.ByClass(atom));
            StateChanged(element, changed, tests.ByTag(element.Tag));
        }

        private void StateChanged(Element element, ElementState changed, ReadOnlySpan<StateTest> tests)
        {
            foreach (ref readonly StateTest test in tests)
            {
                if ((test.States & changed) == 0)
                    continue;
                if (!test.Selector.MatchesCompoundIgnoringState(test.Compound, element))
                    continue;
                _rules.Invalidation.Mark(element, test.Scope, test.Siblings);
            }
        }

        /// <summary>The most a <see cref="Style"/> call changed: what the next stages must redo (Interaction-Plan.md §3.1).</summary>
        public StyleChange LastChange { get; private set; }

        /// <summary>
        /// An element got a new computed style (Interaction-Plan.md U3.6): before and after, the cascade's both. The animator
        /// starts transitions and animations here; it may replace the element's style with an animated one afterwards.
        /// </summary>
        /// <remarks>
        /// Also called, its style unchanged, for each element of a subtree whose root's display turned to or from none
        /// (Tech-Debt S105): those naming an animation when it is rendered again, every one when it stops being rendered,
        /// so what runs there ends and starts again. Then before and after are its style as it stands, possibly the animator's.
        /// </remarks>
        public RestyledHandler Restyled { get; set; }

        /// <summary>
        /// The <c>@keyframes</c> named <paramref name="name"/> (an atom) in the sheets, outside an <c>@media</c> or in one that
        /// matches the viewport; the last one wins; null when none.
        /// </summary>
        public Keyframes FindKeyframes(int name)
        {
            Keyframes found = null;
            foreach (CssStyleSheet sheet in _sheets)
            {
                foreach (Keyframes keyframes in sheet.Keyframes)
                {
                    if (keyframes.Name == name && (keyframes.Media == null || keyframes.Media.Matches(CssViewportWidth, CssViewportHeight, Preferences)))
                        found = keyframes;
                }
            }
            return found;
        }

        /// <summary>
        /// A declared value (a keyframe's) computed for <paramref name="element"/>, as the cascade would compute it there:
        /// var() substituted from the element's custom properties, a font size against the parent's.
        /// </summary>
        public CssValue ComputeValue(Element element, CssProperty property, CssValue value)
        {
            ComputedStyle style = element.Style;
            ComputedStyle parent = (element.Parent as Element)?.Style;
            if (value.Kind == CssValueKind.Unresolved)
            {
                _dark = style != null && IsDark((int)style[CssProperty.ColorScheme].Number);
                value = Substitute(property, (UnresolvedValue)value.Data, element.CustomProperties ?? CustomProperties.Empty, previous: null);
            }
            if (value.Kind is CssValueKind.Initial or CssValueKind.Unset && !CssProperties.IsInherited(property))
                return _initialComputed[(int)property];
            if (value.Kind is CssValueKind.Inherit or CssValueKind.Unset)
                return parent?[property] ?? _initialComputed[(int)property];
            if (property == CssProperty.FontSize)
                return CssValue.Length(ComputeFontSize(value, parent, parent?.FontSize ?? _mediumFontSize), CssUnit.Px);
            var context = new ValueContext(style?.FontSize ?? _mediumFontSize, element.Parent is Document ? _mediumFontSize : _rootFontSize,
                ViewportWidth, ViewportHeight, DeviceScale, _zoomed);
            return ValueComputer.Compute(property, value, context, parent);
        }

        /// <summary>
        /// Styles what is dirty, found through the child flags: every subtree whose root is style-dirty, and each element
        /// that is self-dirty with the children its new style reaches (<see cref="NodeFlags.SelfStyleDirty"/>). Each restyled
        /// element whose computed style changed is marked for layout, or only for paint when nothing but paint-only
        /// properties changed (<see cref="ComputedStyle.Compare"/>).
        /// </summary>
        public void Style(Document document)
        {
            Attach(document);
            LastChange = StyleChange.None;
            ParentNode.CheckListedSiblings(document);
            document.LastInserted = null;
            Element root = document.DocumentElement;
            if (root == null)
                return;
            if (_ancestorCounts.Length < _atoms.Count)
                Array.Resize(ref _ancestorCounts, Math.Max(_atoms.Count, _ancestorCounts.Length * 2));
            if (UseSiblingScans)
                document.SiblingScans.Begin();
            try
            {
                (_scope, _scopeRoot) = (_rules, document);
                Visit(root, null, CustomProperties.Empty, ChildRestyle.None, inFlex: false, inFlexBefore: false, Unrendered.None);
            }
            finally
            {
                document.SiblingScans.End();
                _keyframesFlipped = false;
            }
            document.Flags &= ~(NodeFlags.StyleDirty | NodeFlags.SelfStyleDirty | NodeFlags.ChildStyleDirty);
        }

        /// <summary>What the document's mutations read of the rules: whether they test structure, and what attribute changes reach.</summary>
        private void Attach(Document document)
        {
            document.StructuralSelectors = _rules.StructuralSelectors;
            (document.HasSelectors, document.HasSiblingSelectors) = (_rules.HasSelectors, _rules.HasSiblingSelectors);
            document.SiblingReaches = _rules.SiblingReaches;
            document.StyleInvalidation = _rules.Invalidation;
            _rules.Invalidation.Narrow = UseNarrowInvalidation;
            document.SiblingsByState = _rules.Invalidation.NarrowSiblings = UseSiblingsByState;
            _rules.Invalidation.ScanSiblings = UseSiblingScans;
        }

        /// <summary>Which children a restyled element's new style restyles.</summary>
        private enum ChildRestyle : byte
        {
            None,

            /// <summary>Those whose style took a non-inherited value of the parent (<see cref="ComputedStyle.TakesParentsNonInherited"/>).</summary>
            TakingNonInherited,

            /// <summary>Every child, each going further only as its own style changed.</summary>
            All,

            /// <summary>Every descendant.</summary>
            Subtrees,
        }

        /// <summary>Groups some of whose properties inherit: a child's style reads them from its parent's.</summary>
        private static readonly int InheritingGroups = AllGroups & ~NonInheritedGroups;

        private void CallRestyled(Element element, ComputedStyle before, ComputedStyle after, Unrendered unrendered)
        {
            if (!PerformanceDiagnostics.Enabled)
            {
                Restyled(element, before, after, unrendered);
                return;
            }
            ElementsChanged++;
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            Restyled(element, before, after, unrendered);
            RestyledBytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
        }

        private static Unrendered UnrenderedOf(Unrendered parent, ComputedStyle before, ComputedStyle after)
            => parent | (before?.Display.Keyword == CssKeywords.None ? Unrendered.Before : 0)
                      | (after.Display.Keyword == CssKeywords.None ? Unrendered.Now : 0);

        /// <summary>Rendered before and not now, or the reverse.</summary>
        private static bool Flipped(Unrendered unrendered) => unrendered is Unrendered.Now or Unrendered.Before;

        /// <param name="fromParent">Which children the parent's new style restyles.</param>
        /// <param name="inFlex">Whether the nearest ancestor that makes a box is a flex container, which blockifies the element (<see cref="ChildrenInFlex"/>).</param>
        /// <param name="inFlexBefore"><paramref name="inFlex"/> as it was when the element was last styled.</param>
        /// <param name="parentUnrendered">Whether the parent is rendered, after this pass and before it.</param>
        private void Visit(Element element, ComputedStyle parent, CustomProperties parentCustom, ChildRestyle fromParent, bool inFlex, bool inFlexBefore,
            Unrendered parentUnrendered)
        {
            NodeFlags flags = element.Flags;
            bool subtree = fromParent == ChildRestyle.Subtrees || (flags & NodeFlags.StyleDirty) != 0 || element.Style == null
                           || (!UseNarrowInvalidation && (flags & NodeFlags.SelfStyleDirty) != 0);
            bool restyle = subtree || (flags & NodeFlags.SelfStyleDirty) != 0 || fromParent == ChildRestyle.All
                           || (fromParent == ChildRestyle.TakingNonInherited && element.Style.TakesParentsNonInherited);
            ChildRestyle toChildren = ChildRestyle.None;
            bool childrenInFlex, childrenInFlexBefore;
            Unrendered unrendered;
            if (restyle)
            {
                ComputedStyle before = element.Style;
                CustomProperties customBefore = element.CustomProperties;
                if (before == null && element.Tag == KnownAtoms.Input)
                    FormControl.Of(element);            // its checked attribute into the state before :checked is matched
                element.Style = Compute(element, parent, parentCustom, inFlex);
                childrenInFlex = ChildrenInFlex(element.Style, inFlex);
                childrenInFlexBefore = before == null ? childrenInFlex : ChildrenInFlex(before, inFlexBefore);
                if (element.Parent is Document && element.Style.FontSize != _rootFontSize)
                {
                    _rootFontSize = element.Style.FontSize;
                    ClearCache();                       // rem lengths of every cached style were resolved against the old size
                    subtree = true;                     // and of every element's
                }
                StyleChange change = ComputedStyle.Compare(before, element.Style);
                bool matchUnchanged = !subtree && ((flags & NodeFlags.SelfStyleDirty) == 0 || (flags & NodeFlags.StyleAttributeOnly) != 0);
                StyleChange generated = GeneratedStyles(element, matchUnchanged ? before : null, customBefore, childrenInFlex, childrenInFlex != childrenInFlexBefore);
                if (generated == StyleChange.Transform)
                    generated = StyleChange.Paint;      // only an element's own box is rewritten in place
                if (generated > change)
                    change = generated;
                unrendered = UnrenderedOf(parentUnrendered, before, element.Style);
                if (Restyled != null && (change != StyleChange.None || (_keyframesFlipped && NamesAnimation(element.Style))
                                         || (Flipped(unrendered) && ReachesAnimator(element.Style, unrendered))))
                    CallRestyled(element, before, element.Style, unrendered);
                if (change != StyleChange.None && Images.SvgScene.IsInside(element))
                {
                    change = StyleChange.Paint;         // no CSS box: its svg's scene reads the new style when drawn (SVG-Plan.md SV2)
                    Images.SvgScene.Restyled(element);
                }
                if (change == StyleChange.Layout)
                    element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                else if (change == StyleChange.Paint)
                    element.MarkDirty(NodeFlags.PaintDirty);
                else if (change == StyleChange.Transform)
                    TransformChanged(element);
                if (change > LastChange)
                    LastChange = change;
                toChildren = subtree ? ChildRestyle.Subtrees
                    : !ReferenceEquals(customBefore, element.CustomProperties) ? ChildRestyle.All
                    : ChildrenAffected(before, element.Style);      // the shown style, the animator's
                if (childrenInFlex != childrenInFlexBefore && toChildren < ChildRestyle.All)
                    toChildren = ChildRestyle.All;
            }
            else
            {
                ComputedStyle style = element.Style;
                childrenInFlex = childrenInFlexBefore = ChildrenInFlex(style, inFlex);
                unrendered = UnrenderedOf(parentUnrendered, style, style);
                if (Restyled != null && Flipped(unrendered) && ReachesAnimator(style, unrendered))
                {
                    Restyled(element, style, style, unrendered);
                    toChildren = ChildrenAffected(style, element.Style);
                }
            }
            bool descend = toChildren != ChildRestyle.None || (element.Flags & NodeFlags.ChildStyleDirty) != 0 || Flipped(unrendered);
            element.Flags &= ~(NodeFlags.StyleDirty | NodeFlags.SelfStyleDirty | NodeFlags.ChildStyleDirty | NodeFlags.StyleAttributeOnly);
            if (!descend)
                return;
            Enter(element);
            if (element.Document.HasShadowRoots && FlatTree.Redirects(element))
                VisitFlat(element, toChildren, childrenInFlex, childrenInFlexBefore, unrendered);
            else
            {
                for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
                    Visit(child, element.Style, element.CustomProperties, toChildren, childrenInFlex, childrenInFlexBefore, unrendered);
            }
            Leave(element);
        }

        /// <summary>A host's or slot's flat children (its shadow root's, or the nodes assigned to it), each in its own tree's rules.</summary>
        private void VisitFlat(Element element, ChildRestyle toChildren, bool childrenInFlex, bool childrenInFlexBefore, Unrendered unrendered)
        {
            var children = new List<Node>();
            FlatTree.Children(element, children);
            (RuleSet scope, ParentNode scopeRoot) = (_scope, _scopeRoot);
            foreach (Node node in children)
            {
                if (node is not Element child)
                    continue;
                ParentNode root = child.Parent is ShadowRoot shadow ? shadow : child.Parent == element ? scopeRoot : ScopeOf(child);
                (_scope, _scopeRoot) = (RulesOf(root), root);
                Visit(child, element.Style, element.CustomProperties, toChildren, childrenInFlex, childrenInFlexBefore, unrendered);
            }
            (_scope, _scopeRoot) = (scope, scopeRoot);
        }

        /// <summary>
        /// Whether the children of an element of <paramref name="style"/> are flex items: their box parent, the element's box,
        /// or for <c>display: contents</c> its own box parent (<paramref name="inFlex"/>), is a flex container (CSS Display 3 §2.5, §2.7).
        /// </summary>
        private static bool ChildrenInFlex(ComputedStyle style, bool inFlex)
            => style.Display.Keyword == CssKeywords.Contents ? inFlex : style.MakesItems;

        /// <summary>
        /// Whether an element whose rendering flipped has anything for the animator: what may run on it to end, or an
        /// animation it names to start.
        /// </summary>
        private static bool ReachesAnimator(ComputedStyle style, Unrendered unrendered)
            => unrendered == Unrendered.Now || NamesAnimation(style);

        /// <summary>
        /// What a child's style can have taken from <paramref name="before"/> that <paramref name="after"/> changes: what the
        /// matched-properties cache keys on (the groups that inherit, whether it is a flex container; and the custom properties,
        /// which the caller compares), else only a non-inherited value taken with <c>inherit</c>.
        /// </summary>
        /// <remarks>
        /// An animated element's own groups change in place each frame, and a descendant that takes one whole keeps its
        /// style object while the values move: under such a group every child restyles, the same style or not, so those
        /// that compute from its values follow the frames as they did before P3.
        /// </remarks>
        private static ChildRestyle ChildrenAffected(ComputedStyle before, ComputedStyle after)
        {
            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                if ((InheritingGroups & 1 << g) != 0 && after.Groups[g].IsPrivate)
                    return ChildRestyle.All;
            }
            if (ReferenceEquals(before, after))
                return ChildRestyle.None;
            if (before == null || before.MakesItems != after.MakesItems)
                return ChildRestyle.All;
            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                if ((InheritingGroups & 1 << g) != 0 && !ReferenceEquals(before.Groups[g], after.Groups[g]))
                    return ChildRestyle.All;
            }
            return ChildRestyle.TakingNonInherited;
        }

        // ---- pseudo-elements (CSS Pseudo-Elements 4 §3): ::before and ::after ----

        /// <summary>
        /// The element's <c>::before</c> and <c>::after</c> styles, cascaded from their own rules and inheriting from the
        /// element; null where no rule matches or the content generates nothing. What changed: content coming or going is
        /// a layout change, else as the styles compare.
        /// </summary>
        /// <param name="unchangedMatchBefore">
        /// The element's style before this restyle when nothing it is matched by changed: a restyle coming from its parent
        /// alone, or from its style attribute alone, which pseudo-elements neither match nor cascade
        /// (<see cref="NodeFlags.StyleAttributeOnly"/>). A generated style is then kept without matching or cascading it
        /// again where nothing it reads of the element's style changed (<see cref="GeneratedKept"/>); else null.
        /// </param>
        /// <param name="customBefore">The element's custom properties before this restyle.</param>
        /// <param name="inFlex">Whether the generated boxes are flex items (<see cref="ChildrenInFlex"/>).</param>
        /// <param name="inFlexChanged">Whether <paramref name="inFlex"/> changed with this restyle.</param>
        private StyleChange GeneratedStyles(Element element, ComputedStyle unchangedMatchBefore, CustomProperties customBefore, bool inFlex, bool inFlexChanged)
        {
            ComputedStyle before = element.BeforeStyle, after = element.AfterStyle, marker = element.MarkerStyle;
            bool mayKeep = unchangedMatchBefore != null && !inFlexChanged && GeneratedMayBeKept(unchangedMatchBefore, element.Style);
            bool customChanged = !ReferenceEquals(customBefore, element.CustomProperties);
            element.BeforeStyle = _scope.Before.IsEmpty ? null
                : mayKeep && GeneratedKept(before, unchangedMatchBefore, element.Style, customChanged) ? before : Generated(element, _scope.Before, before, inFlex);
            element.AfterStyle = _scope.After.IsEmpty ? null
                : mayKeep && GeneratedKept(after, unchangedMatchBefore, element.Style, customChanged) ? after : Generated(element, _scope.After, after, inFlex);
            element.MarkerStyle = element.Style.Display.Keyword == CssKeywords.ListItem && element.Style.ListStyleType.Keyword != CssKeywords.None
                ? mayKeep && GeneratedKept(marker, unchangedMatchBefore, element.Style, customChanged) ? marker : InheritedOnly(element, marker, inFlex) : null;
            StyleChange first = Change(before, element.BeforeStyle), second = Change(after, element.AfterStyle), third = Change(marker, element.MarkerStyle);
            StyleChange most = first > second ? first : second;
            return third > most ? third : most;

            static StyleChange Change(ComputedStyle was, ComputedStyle now)
                => was == null || now == null ? (was == now ? StyleChange.None : StyleChange.Layout) : ComputedStyle.Compare(was, now);
        }

        /// <summary>
        /// Whether the element's new style leaves what every generated style takes from it as it was: the groups that inherit,
        /// none of them an animation's own (whose values move in place). Whether they are flex items is the caller's.
        /// </summary>
        private static bool GeneratedMayBeKept(ComputedStyle was, ComputedStyle now)
        {
            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                if ((InheritingGroups & 1 << g) != 0 && (now.Groups[g].IsPrivate || !ReferenceEquals(was.Groups[g], now.Groups[g])))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Whether <paramref name="generated"/> (null: none to keep) reads nothing of the element's style that changed: a
        /// non-inherited value only when it took one with <c>inherit</c>, and custom properties only when it read one.
        /// </summary>
        private static bool GeneratedKept(ComputedStyle generated, ComputedStyle was, ComputedStyle now, bool customChanged)
        {
            if (generated == null || customChanged && generated.ReadsCustom)
                return false;
            if (generated.TakesParentsNonInherited)
            {
                for (int g = 0; g < CssProperties.GroupCount; g++)
                {
                    if (!ReferenceEquals(was.Groups[g], now.Groups[g]))
                        return false;
                }
            }
            return true;
        }

        /// <summary>A style inheriting from the element and setting nothing else: a list marker's (no ::marker rules are read yet).</summary>
        private ComputedStyle InheritedOnly(Element element, ComputedStyle previous, bool inFlex)
        {
            _matched.Clear();
            Cascade([]);
            return ComputeValues(element.Style, element.CustomProperties, isRoot: false, previous, generated: true, inFlex);
        }

        private ComputedStyle Generated(Element element, RuleBuckets rules, ComputedStyle previous, bool inFlex)
        {
            Match(element, rules);
            if (_matched.Count == 0)
                return null;
            Cascade([]);
            CustomProperties custom = CascadeCustom(element.CustomProperties, [], previous: null);
            ComputedStyle style = ComputeValues(element.Style, custom, isRoot: false, previous, generated: true, inFlex);
            return style.Content.Kind == CssValueKind.Content && style.Display.Keyword != CssKeywords.None ? style : null;
        }

        // ---- the ancestor filter: counts of the atoms of the elements the walk is inside ----

        private void Enter(Element element) => Count(element, 1);

        private void Leave(Element element) => Count(element, -1);

        private void Count(Element element, int delta)
        {
            Bump(element.Tag, delta);
            if (element.Id != AtomTable.None)
                Bump(element.Id, delta);
            foreach (int atom in element.Classes)
                Bump(atom, delta);
        }

        private void Bump(int atom, int delta)
        {
            if (atom >= _ancestorCounts.Length)
                Array.Resize(ref _ancestorCounts, Math.Max(atom + 1, _ancestorCounts.Length * 2));
            _ancestorCounts[atom] += delta;
            ulong bit = RuleEntry.AncestorBit(atom);
            int index = System.Numerics.BitOperations.TrailingZeroCount(bit);
            _signatureCounts[index] += delta;
            if (_signatureCounts[index] == 0)
                _ancestorSignature &= ~bit;
            else
                _ancestorSignature |= bit;
        }

        private bool AncestorsMayMatch(RuleEntry entry)
        {
            if ((entry.AncestorSignature & ~_ancestorSignature) != 0)
                return false;
            foreach (int atom in entry.Selector.AncestorAtoms)
            {
                if (atom >= _ancestorCounts.Length || _ancestorCounts[atom] == 0)
                    return false;
            }
            return true;
        }

        // ---- matching ----

        private void Match(Element element, RuleBuckets rules)
        {
            PhaseStart start = PhaseStart.Now();
            _matched.Clear();
            if (element.Id != AtomTable.None)
                Collect(rules.ById(element.Id), element);
            foreach (int atom in element.Classes)
                Collect(rules.ByClass(atom), element);
            Collect(rules.ByTag(element.Tag), element);
            Collect(rules.Universal, element);
            SortMatched();
            if (PerformanceDiagnostics.Enabled)
                _matching = _matching.Add(start);
        }

        /// <summary>Few matches per element: an insertion sort into cascade order, stable for equal priorities.</summary>
        private void SortMatched()
        {
            for (int i = 1; i < _matched.Count; i++)
            {
                RuleEntry entry = _matched[i];
                int j = i - 1;
                while (j >= 0 && _matched[j].Priority > entry.Priority)
                {
                    _matched[j + 1] = _matched[j];
                    j--;
                }
                _matched[j + 1] = entry;
            }
        }

        private void Collect(RuleEntry[] entries, Element element)
        {
            foreach (RuleEntry entry in entries)
            {
                if (UseAncestorFilter && !AncestorsMayMatch(entry))
                {
                    SelectorsRejectedByFilter++;
                    continue;
                }
                SelectorsMatched++;
                if (entry.Selector.Matches(element))
                    _matched.Add(entry);
            }
        }

        // ---- the cascade ----

        /// <summary>
        /// The element's style under <paramref name="parent"/>, blockified when <paramref name="inFlex"/>. Groups equal to the element's present style's are kept, and
        /// that style itself when all are, so a restyle that changes nothing allocates nothing; groups equal to the previous
        /// sibling's are shared.
        /// </summary>
        private ComputedStyle Compute(Element element, ComputedStyle parent, CustomProperties parentCustom, bool inFlex)
        {
            ElementsStyled++;
            Match(element, _scope.Elements);
            if (element.Document.HasShadowRoots)
            {
                MatchAcrossShadows(element);
                SortMatched();
            }
            CssDeclaration[] inline = StyleAttribute(element);
            bool isRoot = element.Parent is Document;
            CssValue? ratio = AttributeRatio(element);
            CssDeclaration[] hints = SvgHints(element);
            CacheKey key = default;
            bool cacheable = UseMatchedPropertiesCache && !isRoot && parent != null && ratio == null && hints == null
                             && (inline.Length == 0 || UseStyleAttributeCache && element.StyleAttributeShared)
                             && !MatchedInheritNonInherited() && !KeyedGroupIsPrivate(parent);
            if (cacheable)
            {
                if (_keyScratch.Length < _matched.Count)
                    _keyScratch = new int[_matched.Count * 2];
                key = new CacheKey(_matched, inline, parent, parentCustom, inFlex, _keyScratch);
                if (_cache.TryGetValue(key, out (ComputedStyle Style, CustomProperties Custom) cached))
                {
                    CacheHits++;
                    _hitsSinceClear++;
                    element.CustomProperties = SameLayer(cached.Custom, element.CustomProperties);
                    return cached.Style;
                }
            }
            Cascade(inline);
            if (ratio != null && _declaredState[(int)CssProperty.AspectRatio] == 0)
            {
                _declared[(int)CssProperty.AspectRatio] = ratio.Value;      // a presentational hint: below every rule
                _declaredState[(int)CssProperty.AspectRatio] = 1;
                _declaredGroups |= 1 << (int)CssProperties.Group(CssProperty.AspectRatio);
            }
            if (hints != null)
            {
                foreach (CssDeclaration hint in hints)
                {
                    if (hint.IsCustom || _declaredState[(int)hint.Property] != 0)
                        continue;
                    _declared[(int)hint.Property] = hint.Value;     // a presentation attribute: below every rule (SVG 2 §6.6)
                    _declaredState[(int)hint.Property] = 1;
                    _declaredGroups |= 1 << (int)CssProperties.Group(hint.Property);
                }
            }
            ComputedStyle previous = element.Style;
            CustomProperties custom = CascadeCustom(parentCustom, inline, element.CustomProperties);
            element.CustomProperties = custom;
            _sibling = element.PreviousElementSibling?.Style;
            ComputedStyle style = ComputeValues(parent, custom, isRoot, previous, generated: false, inFlex);
            _sibling = null;
            // A non-inherited value taken with inherit, which a var() or a style attribute can bring in past the matched
            // rules' check, comes from what the key leaves out. Equal keys take it alike, so the style is just not kept.
            if (cacheable && !style.TakesParentsNonInherited)
            {
                if (_cache.Count >= _cacheCapacity)
                {
                    // Doubled only where the cache earns it: a page of mostly unique keys would pay for keys never hit.
                    if (_hitsSinceClear >= _cache.Count && _cacheCapacity < MaxMatchedPropertiesCapacity)
                    {
                        _cacheCapacity *= 2;
                        _cache.EnsureCapacity(_cacheCapacity);
                    }
                    ClearCache();
                }
                _cache[Own(key)] = (style, custom);
            }
            return style;
        }

        /// <summary>
        /// <paramref name="previous"/> where it is the same layer as <paramref name="cached"/>, another element's under an equal
        /// key: the element's own set keeps its identity, so its children are not restyled for a copy.
        /// </summary>
        private static CustomProperties SameLayer(CustomProperties cached, CustomProperties previous)
            => previous != null && !ReferenceEquals(cached, previous) && cached.Over != null && previous.IsOver(cached.Over)
               && previous.OwnSameAs(cached.OwnNames, cached.OwnValues) ? previous : cached;

        private bool MatchedInheritNonInherited()
        {
            foreach (RuleEntry entry in _matched)
            {
                if (entry.InheritsNonInherited)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// A group the cache keys on is an animated parent's own, rewritten in place each frame: a key on it would find
        /// a style computed from an earlier frame's values (S52, Performance-Plan.md P2).
        /// </summary>
        private static bool KeyedGroupIsPrivate(ComputedStyle parent)
        {
            foreach (int g in InheritingGroupIndices)
            {
                if (parent.Groups[g].IsPrivate)
                    return true;
            }
            return false;
        }

        /// <summary><see cref="InheritingGroups"/>' groups, in order: what the cache's key takes from the parent.</summary>
        private static readonly int[] InheritingGroupIndices = Indices(InheritingGroups);

        private static int[] Indices(int groups)
        {
            var indices = new List<int>();
            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                if ((groups & 1 << g) != 0)
                    indices.Add(g);
            }
            return indices.ToArray();
        }

        /// <summary>The key with its rule indices copied into the arena, to insert.</summary>
        private CacheKey Own(CacheKey key)
        {
            if (_keyArenaUsed + key.Count > _keyArena.Length)
            {
                // Keys already in the cache keep the old array; the new one is free from its start.
                _keyArena = new int[Math.Max(_keyArena.Length * 2, key.Count)];
                _keyArenaUsed = 0;
            }
            CacheKey owned = key.CopyTo(_keyArena, _keyArenaUsed);
            _keyArenaUsed += key.Count;
            return owned;
        }

        /// <summary>
        /// An img's or a canvas's width and height attributes as its aspect-ratio, auto w / h (HTML §15.4.4's mapping); null
        /// without both as numbers.
        /// </summary>
        private static CssValue? AttributeRatio(Element element)
        {
            if (element.Tag is not (KnownAtoms.Img or KnownAtoms.Canvas)
                || !float.TryParse(element.GetAttribute(KnownAtoms.Width), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float width)
                || !float.TryParse(element.GetAttribute(KnownAtoms.Height), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float height))
                return null;
            return CssValue.List(new ValueList([CssValue.FromKeyword(CssKeywords.Auto), CssValue.FromNumber(width), CssValue.FromNumber(height)]));
        }

        private readonly Dictionary<string, CssDeclaration[]> _svgHints = new Dictionary<string, CssDeclaration[]>(StringComparer.Ordinal);

        /// <summary>
        /// An SVG element's presentation attributes as declarations (Web-Pages-Plan.md WE14), applied below every rule; null
        /// for an element without any. Parsed once per text; a value CSS does not take is dropped without a diagnostic.
        /// </summary>
        private CssDeclaration[] SvgHints(Element element)
        {
            if (element.Namespace != ElementNamespace.Svg)
                return null;
            System.Text.StringBuilder text = null;
            foreach (string name in Images.SvgScene.PresentationAttributes)
            {
                int atom = _atoms.Find(name);
                if (atom == AtomTable.None || element.GetAttribute(atom) is not { } value)
                    continue;
                (text ??= new System.Text.StringBuilder()).Append(name).Append(':').Append(value);
                if (name == "font-size" && float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
                    text.Append("px");                  // a presentation attribute's length may be a bare number of user units (SVG 2 §6.6)
                text.Append(';');
            }
            if (text == null)
                return null;
            string key = text.ToString();
            if (!_svgHints.TryGetValue(key, out CssDeclaration[] hints))
                _svgHints[key] = hints = CssStyleSheet.ParseStyleAttribute(key, "(presentation attributes)", _atoms, new Diagnostics(), out _);
            return hints;
        }

        private CssDeclaration[] StyleAttribute(Element element)
        {
            string text = element.GetAttribute(KnownAtoms.Style);
            if (text == null)
                return [];
            if (!ReferenceEquals(text, element.StyleAttributeText))
            {
                CssDeclaration[] shared = UseStyleAttributeCache ? FindAttributeBlock(text) : null;
                if (shared != null)
                    StyleAttributesShared++;
                element.StyleAttributeDeclarations = shared ?? ParseStyleAttribute(element, text);
                element.StyleAttributeText = text;
                element.StyleAttributeShared = shared != null;
            }
            return element.StyleAttributeDeclarations;
        }

        /// <remarks>
        /// A text whose parse reported anything is not kept, so it is parsed, and reports, for each element given it as
        /// before P21; an invalid style attribute is not worth a store of diagnostics to replay. A kept text's viewport
        /// units need no keeping: the flag they set stays for the engine's life, longer than any block.
        /// </remarks>
        private CssDeclaration[] ParseStyleAttribute(Element element, string text)
        {
            PhaseStart start = PhaseStart.Now();
            int reported = _diagnostics.Reported;
            string source = (element.Document.Source ?? "(document)") + " style attribute";
            CssDeclaration[] declarations = CssStyleSheet.ParseStyleAttribute(text, source, _atoms, _diagnostics, out bool viewportUnits);
            _attributesUseViewportUnits |= viewportUnits;
            if (UseStyleAttributeCache && _diagnostics.Reported == reported)
                KeepAttributeBlock(text, declarations);
            if (PerformanceDiagnostics.Enabled)
                _attributeParsing = _attributeParsing.Add(start);
            return declarations;
        }

        private CssDeclaration[] FindAttributeBlock(string text)
        {
            if (_attributeBlocks.TryGetValue(text, out CssDeclaration[] block))
                return block;
            if (_olderAttributeBlocks.TryGetValue(text, out block))
                KeepAttributeBlock(text, block);
            return block;
        }

        private void KeepAttributeBlock(string text, CssDeclaration[] block)
        {
            if (_attributeBlocks.Count >= AttributeBlockCapacity)
            {
                (_attributeBlocks, _olderAttributeBlocks) = (_olderAttributeBlocks, _attributeBlocks);
                _attributeBlocks.Clear();
            }
            _attributeBlocks[text] = block;
        }

        /// <summary>
        /// The declared value of each longhand: normal declarations in cascade order (user agent, author, style attribute),
        /// then important ones above them (author, style attribute, then user agent).
        /// </summary>
        private void Cascade(CssDeclaration[] inline)
        {
            PhaseStart start = PhaseStart.Now();
            Array.Clear(_declaredState);
            _declaredGroups = 0;
            foreach (RuleEntry entry in _matched)
            {
                if (entry.HasLonghands)
                    Apply(entry.Rule.Declarations, important: false);
            }
            Apply(inline, important: false);
            bool layered = false;
            foreach (RuleEntry entry in _matched)
            {
                if (entry.Origin == CssOrigin.Author && entry.HasImportant)
                {
                    if (entry.Layered)
                        layered = true;
                    else
                        Apply(entry.Rule.Declarations, important: true);
                }
            }
            if (layered)
                ApplyLayeredImportant();
            Apply(inline, important: true);
            foreach (RuleEntry entry in _matched)
            {
                if (entry.Origin == CssOrigin.UserAgent && entry.HasImportant)
                    Apply(entry.Rule.Declarations, important: true);
            }
            if (PerformanceDiagnostics.Enabled)
                _cascade = _cascade.Add(start);
        }

        private readonly List<RuleEntry> _important = new List<RuleEntry>();

        /// <summary>
        /// Important declarations of layered rules, applied again in the order they win (CSS Cascade 5 §6.4): over the
        /// unlayered ones applied first, earlier layers last.
        /// </summary>
        private void ApplyLayeredImportant()
        {
            _important.Clear();
            foreach (RuleEntry entry in _matched)
            {
                if (entry.Origin != CssOrigin.Author || !entry.HasImportant)
                    continue;
                int at = _important.Count;
                while (at > 0 && _important[at - 1].ImportantPriority > entry.ImportantPriority)
                    at--;
                _important.Insert(at, entry);
            }
            foreach (RuleEntry entry in _important)
                Apply(entry.Rule.Declarations, important: true);
        }

        private void Apply(CssDeclaration[] declarations, bool important)
        {
            foreach (CssDeclaration declaration in declarations)
            {
                if (declaration.IsCustom || declaration.Important != important)
                    continue;
                _declared[(int)declaration.Property] = declaration.Value;
                _declaredState[(int)declaration.Property] = important ? (byte)2 : (byte)1;
                _declaredGroups |= 1 << (int)CssProperties.Group(declaration.Property);
            }
        }

        /// <summary>
        /// Custom properties inherit; the element's own, normal then important, each in matched order then the style
        /// attribute's, override them. Merged in scratch, so the result is the parent's when the element's own change
        /// nothing, <paramref name="previous"/> when it is the same layer over the same set, and otherwise a layer over the
        /// parent's that reuses <paramref name="previous"/>'s arrays when its own are the same (Tech-Debt S60).
        /// </summary>
        private CustomProperties CascadeCustom(CustomProperties inherited, CssDeclaration[] inline, CustomProperties previous)
        {
            PhaseStart start = PhaseStart.Now();
            CustomProperties custom = MergedCustom(inherited, inline, previous);
            if (PerformanceDiagnostics.Enabled)
                _custom = _custom.Add(start);
            return custom;
        }

        private CustomProperties MergedCustom(CustomProperties inherited, CssDeclaration[] inline, CustomProperties previous)
        {
            bool rules = false, important = false;
            foreach (RuleEntry entry in _matched)
            {
                rules |= entry.HasCustom;
                important |= entry.HasCustom && entry.HasImportant;
            }
            bool attribute = HasCustom(inline);
            if (!rules && !attribute)
                return inherited;
            _customCount = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                bool importantPass = pass == 1;
                if (importantPass && !important && !attribute)
                    break;
                foreach (RuleEntry entry in _matched)
                {
                    if (entry.HasCustom && (!importantPass || entry.HasImportant))
                        MergeCustom(entry.Rule.Declarations, importantPass, inherited);
                }
                if (attribute)
                    MergeCustom(inline, importantPass, inherited);
            }
            ReadOnlySpan<int> names = _customNames.AsSpan(0, _customCount);
            ReadOnlySpan<string> values = _customValues.AsSpan(0, _customCount);
            if (Inherits(inherited, names, values))
                return inherited;
            if (previous != null && previous.OwnSameAs(names, values))
                return previous.IsOver(inherited) ? previous : CustomProperties.Layer(previous.OwnNames, previous.OwnValues, inherited);
            return CustomProperties.Layer(names.ToArray(), values.ToArray(), inherited);
        }

        /// <summary>Whether every one of <paramref name="names"/> has its value in <paramref name="inherited"/> already.</summary>
        private static bool Inherits(CustomProperties inherited, ReadOnlySpan<int> names, ReadOnlySpan<string> values)
        {
            for (int i = 0; i < names.Length; i++)
            {
                if (!string.Equals(inherited.Get(names[i]), values[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        private static bool HasCustom(CssDeclaration[] declarations)
        {
            foreach (CssDeclaration declaration in declarations)
            {
                if (declaration.IsCustom)
                    return true;
            }
            return false;
        }

        /// <remarks>
        /// The CSS-wide keywords (CSS Variables 1 §2, CSS Cascade 4 §7.3): <c>initial</c> makes the property invalid (null),
        /// <c>inherit</c> and <c>unset</c> take the parent's value, and <c>revert</c> does too, as only the user-agent sheet
        /// is below the author's and it sets none.
        /// </remarks>
        private void MergeCustom(CssDeclaration[] declarations, bool important, CustomProperties inherited)
        {
            foreach (CssDeclaration declaration in declarations)
            {
                if (!declaration.IsCustom || declaration.Important != important)
                    continue;
                string text = declaration.CustomText;
                switch (CssWideKeyword(text))
                {
                    case CssValueKind.Initial:
                        text = null;
                        break;
                    case CssValueKind.Unset:
                        text = inherited.Get(declaration.CustomName);
                        break;
                }
                SetCustom(declaration.CustomName, text);
            }
        }

        /// <summary><see cref="CssValueKind.Initial"/> or <see cref="CssValueKind.Unset"/> (inherit, unset, revert) for a CSS-wide keyword, else none.</summary>
        private static CssValueKind CssWideKeyword(string text)
        {
            if (text.Length > 16)
                return CssValueKind.None;
            ReadOnlySpan<char> word = text.AsSpan().Trim();
            if (word.Equals("initial", StringComparison.OrdinalIgnoreCase))
                return CssValueKind.Initial;
            if (word.Equals("inherit", StringComparison.OrdinalIgnoreCase) || word.Equals("unset", StringComparison.OrdinalIgnoreCase)
                || word.Equals("revert", StringComparison.OrdinalIgnoreCase) || word.Equals("revert-layer", StringComparison.OrdinalIgnoreCase))
                return CssValueKind.Unset;
            return CssValueKind.None;
        }

        /// <summary>Sets <paramref name="name"/> in the scratch, kept sorted by atom; a null value marks it invalid.</summary>
        private void SetCustom(int name, string value)
        {
            int index = Array.BinarySearch(_customNames, 0, _customCount, name);
            if (index >= 0)
            {
                _customValues[index] = value;
                return;
            }
            if (_customCount == _customNames.Length)
            {
                Array.Resize(ref _customNames, Math.Max(4, _customCount * 2));
                Array.Resize(ref _customValues, Math.Max(4, _customCount * 2));
            }
            int at = ~index;
            Array.Copy(_customNames, at, _customNames, at + 1, _customCount - at);
            Array.Copy(_customValues, at, _customValues, at + 1, _customCount - at);
            _customNames[at] = name;
            _customValues[at] = value;
            _customCount++;
        }

        // ---- computed values ----

        /// <param name="generated">
        /// A pseudo-element's or a marker's style, which nothing inherits from: it notes whether it read a custom property
        /// (<see cref="ComputedStyle.ReadsCustom"/>), so that one reading none is kept when only its element's change (Tech-Debt S60).
        /// </param>
        /// <param name="inFlex">Whether the box is a flex item, which blockifies it: its box parent, not always <paramref name="parent"/>'s element, is a flex container (<see cref="ChildrenInFlex"/>).</param>
        /// <summary>
        /// The primary font's "0" advance and x-height in px for a family list, weight, slant and size (Web-Pages-Plan.md
        /// WE18): what ch and ex resolve against, given by the view from its layout's text port, so style resolves fonts as
        /// text layout matches them without depending on layout. Unset (an engine on its own), ch and ex are half an em.
        /// </summary>
        public Func<FontFamily[], int, bool, float, (float Zero, float XHeight)> FontMetrics
        {
            get => _fontMetrics;
            set
            {
                _fontMetrics = value;
                _fontMetricsCache.Clear();
            }
        }

        private Func<FontFamily[], int, bool, float, (float Zero, float XHeight)> _fontMetrics;

        /// <summary>ch and ex as text layout would draw them through <paramref name="text"/>: the font it matches, "0" shaped, the face's x-height.</summary>
        public static Func<FontFamily[], int, bool, float, (float Zero, float XHeight)> FontMetricsOf(Layout.ITextPort text)
        {
            var zero = new List<Layout.TextGlyph>();
            return (families, weight, italic, size) =>
            {
                int font = text.MatchFont(families, weight, italic);
                text.Shape(font, size, "0", zero);
                return (zero.Count > 0 ? zero[0].Advance : size / 2, text.Metrics(font, size).XHeight);
            };
        }
        private readonly Dictionary<(FontFamily[] Families, int Weight, bool Italic, float Size), (float Zero, float XHeight)> _fontMetricsCache = new();
        private ElementFontUnits _fontUnitsField;
        private ElementFontUnits _fontUnits => _fontUnitsField ??= new ElementFontUnits(this);

        /// <summary>The element being computed's font-relative bases, looked up only when a ch or ex length asks (<see cref="FontMetrics"/>).</summary>
        private sealed class ElementFontUnits(StyleEngine engine) : FontUnits
        {
            private ComputedStyle _parent;
            private int _compute;
            private float _size, _ch, _ex;
            private bool _known;

            public void Reset(ComputedStyle parent, int compute, float size) => (_parent, _compute, _size, _known) = (parent, compute, size, false);

            public override float Ch => Resolve().Ch;
            public override float Ex => Resolve().Ex;

            private (float Ch, float Ex) Resolve()
            {
                if (_known)
                    return (_ch, _ex);
                _known = true;
                (_ch, _ex) = (_size / 2, _size / 2);
                if (engine._fontMetrics == null)
                    return (_ch, _ex);
                bool own = (_compute & 1 << (int)CssGroup.Font) != 0;
                var families = Value(CssProperty.FontFamily, own).Data as FontFamily[];
                CssValue weightValue = Value(CssProperty.FontWeight, own);
                float parentWeight = _parent?[CssProperty.FontWeight].Number ?? 400;
                int weight = (int)(weightValue.Kind == CssValueKind.Number ? weightValue.Number : ValueComputer.Weight(weightValue, parentWeight));
                bool italic = Value(CssProperty.FontStyle, own).Keyword is not CssKeywords.Normal;
                if (families == null)
                    return (_ch, _ex);
                var key = (families, weight, italic, _size);
                if (!engine._fontMetricsCache.TryGetValue(key, out var metrics))
                    engine._fontMetricsCache[key] = metrics = engine._fontMetrics(families, weight, italic, _size);
                (_ch, _ex) = (metrics.Zero, metrics.XHeight);
                return (_ch, _ex);
            }

            /// <summary>A font property as the element has it: its own declared or computed value, else the parent's, else initial.</summary>
            private CssValue Value(CssProperty property, bool own)
            {
                CssValue value = own ? engine._computed[(int)property] : CssValue.Inherit;
                return value.Kind switch
                {
                    CssValueKind.Inherit => _parent != null ? _parent[property] : engine._initialComputed[(int)property],
                    CssValueKind.Initial => engine._initialComputed[(int)property],
                    _ => value,
                };
            }
        }

        private ComputedStyle ComputeValues(ComputedStyle parent, CustomProperties custom, bool isRoot, ComputedStyle previous, bool generated, bool inFlex)
        {
            PhaseStart start = PhaseStart.Now();
            ComputedStyle style = Values(parent, custom, isRoot, previous, generated, inFlex);
            if (PerformanceDiagnostics.Enabled)
                _values = _values.Add(start);
            return style;
        }

        private ComputedStyle Values(ComputedStyle parent, CustomProperties custom, bool isRoot, ComputedStyle previous, bool generated, bool inFlex)
        {
            int substitutions = _substitutions;
            // Groups the cascade left alone are taken whole: an inherited group from the parent, a non-inherited one as
            // initial. Values are worked out only for the rest: groups with declarations, every group at the root, the
            // box group where blockification may change display, and a mixed group whose parent's inherited part differs.
            int compute = parent == null ? AllGroups : _declaredGroups;
            if (inFlex)
                compute |= 1 << (int)CssGroup.Box;
            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                if ((compute & 1 << g) == 0 && ((InheritedGroups | NonInheritedGroups) & 1 << g) == 0 && !InheritedPartIsInitial(g, parent))
                    compute |= 1 << g;
            }

            bool takesParentsNonInherited = false;
            _dark = UsedSchemeIsDark(parent, custom, previous);
            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                if ((compute & 1 << g) == 0)
                    continue;
                foreach (CssProperty property in CssProperties.PropertiesOf((CssGroup)g))
                {
                    int i = (int)property;
                    CssValue value = _declaredState[i] != 0 ? _declared[i] : CssProperties.IsInherited(property) && parent != null ? CssValue.Inherit : CssValue.Initial;
                    if (value.Kind == CssValueKind.Unresolved)
                        value = Substitute(property, (UnresolvedValue)value.Data, custom, previous);
                    if (value.Kind == CssValueKind.Unset)
                        value = CssProperties.IsInherited(property) ? CssValue.Inherit : CssValue.Initial;
                    if (value.Kind == CssValueKind.Inherit && parent == null)
                        value = CssValue.Initial;
                    takesParentsNonInherited |= value.Kind == CssValueKind.Inherit && !CssProperties.IsInherited(property);
                    _computed[i] = value;
                }
            }

            float fontSize = parent?.FontSize ?? _mediumFontSize;
            if ((compute & 1 << (int)CssGroup.Font) != 0)
            {
                fontSize = ComputeFontSize(_computed[(int)CssProperty.FontSize], parent, fontSize);
                _computed[(int)CssProperty.FontSize] = CssValue.Length(fontSize, CssUnit.Px);
            }
            if ((compute & 1 << (int)CssGroup.Text) != 0)
                _computed[(int)CssProperty.Color] = CssValue.Color(ComputeColor(parent));
            _fontUnits.Reset(parent, compute, fontSize);
            var context = new ValueContext(fontSize, isRoot ? _mediumFontSize : _rootFontSize, ViewportWidth, ViewportHeight, DeviceScale, _zoomed, _fontUnits);

            for (int g = 0; g < CssProperties.GroupCount; g++)
            {
                if ((compute & 1 << g) == 0)
                    continue;
                foreach (CssProperty property in CssProperties.PropertiesOf((CssGroup)g))
                {
                    if (property is CssProperty.FontSize or CssProperty.Color)
                        continue;
                    int i = (int)property;
                    CssValue value = _computed[i];
                    _computed[i] = value.Kind switch
                    {
                        CssValueKind.Inherit => parent[property],
                        CssValueKind.Initial => _initialComputed[i],
                        _ => ValueComputer.Compute(property, value, context, parent),
                    };
                }
            }
            ValueComputer.Adjust(_computed, inFlex, isRoot, compute);

            bool readsCustom = generated && _substitutions != substitutions;
            bool sameGroups = previous != null && !previous.HasPrivateGroups && previous.TakesParentsNonInherited == takesParentsNonInherited
                              && previous.ReadsCustom == readsCustom;
            for (int g = 0; g < _groups.Length; g++)
            {
                if ((compute & 1 << g) == 0)
                    _groups[g] = (InheritedGroups & 1 << g) != 0 ? parent.Groups[g] : _initialGroups[g];
                else
                    _groups[g] = Share(g, parent, previous);
                sameGroups &= ReferenceEquals(_groups[g], previous?.Groups[g]);
            }
            return sameGroups ? previous : new ComputedStyle((StyleGroup[])_groups.Clone(), takesParentsNonInherited, readsCustom: readsCustom);
        }

        /// <summary>
        /// Whether the element's used colour scheme (CSS Color Adjust 1 §2.1) is dark, for <c>light-dark()</c>: dark where its
        /// <c>color-scheme</c> lists dark and either not light or the person prefers dark (<see cref="Preferences"/>).
        /// </summary>
        private bool UsedSchemeIsDark(ComputedStyle parent, CustomProperties custom, ComputedStyle previous)
        {
            int i = (int)CssProperty.ColorScheme;
            CssValue value = _declaredState[i] != 0 ? _declared[i] : CssValue.Inherit;
            if (value.Kind == CssValueKind.Unresolved)
                value = Substitute(CssProperty.ColorScheme, (UnresolvedValue)value.Data, custom, previous);
            int schemes = value.Kind switch
            {
                CssValueKind.Number => (int)value.Number,
                CssValueKind.Inherit or CssValueKind.Unset when parent != null => (int)parent[CssProperty.ColorScheme].Number,
                _ => 0,
            };
            return IsDark(schemes);
        }

        /// <summary>Whether <paramref name="style"/>'s used colour scheme is dark (<see cref="UsedSchemeIsDark"/>).</summary>
        internal bool IsDark(ComputedStyle style) => IsDark((int)style[CssProperty.ColorScheme].Number);

        private bool IsDark(int schemes)
            => (schemes & CssValueParser.SchemeDark) != 0
               && ((schemes & CssValueParser.SchemeLight) == 0 || Preferences.ColorScheme == PreferredColorScheme.Dark);

        /// <summary>A mixed group's inherited properties have their initial values in the parent, so the initial group fits.</summary>
        private bool InheritedPartIsInitial(int group, ComputedStyle parent)
        {
            StyleGroup parents = parent.Groups[group], initial = _initialGroups[group];
            if (ReferenceEquals(parents, initial))
                return true;
            ReadOnlySpan<CssProperty> members = CssProperties.PropertiesOf((CssGroup)group);
            for (int slot = 0; slot < members.Length; slot++)
            {
                if (CssProperties.IsInherited(members[slot]) && !parents.SameSlot(initial, slot))
                    return false;
            }
            return true;
        }

        private float ComputeFontSize(CssValue value, ComputedStyle parent, float parentFontSize)
        {
            if (value.Kind == CssValueKind.Inherit)
                return parentFontSize;
            if (value.Kind == CssValueKind.Initial)
                value = _initial[(int)CssProperty.FontSize];
            var context = new ValueContext(parentFontSize, parent == null ? _mediumFontSize : _rootFontSize, ViewportWidth, ViewportHeight, DeviceScale, _zoomed);
            return ValueComputer.FontSize(value, parentFontSize, context);
        }

        private uint ComputeColor(ComputedStyle parent)
        {
            CssValue value = _computed[(int)CssProperty.Color];
            uint parentColor = parent != null ? parent.Color.Rgba : _initial[(int)CssProperty.Color].Rgba;
            if (value.Kind == CssValueKind.Inherit || value.IsKeyword(CssKeywords.Currentcolor))
                return parentColor;
            if (value.Kind == CssValueKind.Initial)
                value = _initial[(int)CssProperty.Color];
            return value.Rgba;
        }

        private static CompactValue[][] Scratch()
        {
            var scratch = new CompactValue[CssProperties.GroupCount][];
            for (int g = 0; g < scratch.Length; g++)
                scratch[g] = new CompactValue[CssProperties.GroupSize((CssGroup)g)];
            return scratch;
        }

        private static object[][] ObjectScratch()
        {
            var scratch = new object[CssProperties.GroupCount][];
            for (int g = 0; g < scratch.Length; g++)
                scratch[g] = new object[CssProperties.GroupSize((CssGroup)g)];
            return scratch;
        }

        /// <summary>The group's computed values, compact, into the scratch; returns whether any has an object.</summary>
        private bool GroupValues(int group)
        {
            CompactValue[] values = _groupScratch[group];
            object[] objects = _objectScratch[group];
            ReadOnlySpan<CssProperty> members = CssProperties.PropertiesOf((CssGroup)group);
            bool anyObject = false;
            for (int slot = 0; slot < members.Length; slot++)
            {
                CssValue value = _computed[(int)members[slot]];
                values[slot] = new CompactValue(value);
                objects[slot] = value.Data;
                anyObject |= value.Data != null;
            }
            return anyObject;
        }

        private StyleGroup NewGroup(int group, bool anyObject)
            => new StyleGroup((CompactValue[])_groupScratch[group].Clone(), anyObject ? (object[])_objectScratch[group].Clone() : null);

        /// <summary>
        /// The group's computed values as the parent's, the initial, the previous style's or the previous sibling's group
        /// when equal; only a new combination is allocated. An animated style's own groups are never taken (S52, Performance-Plan.md P2).
        /// </summary>
        private StyleGroup Share(int group, ComputedStyle parent, ComputedStyle previous)
        {
            bool anyObject = GroupValues(group);
            ReadOnlySpan<CompactValue> values = _groupScratch[group];
            ReadOnlySpan<object> objects = _objectScratch[group];
            StyleGroup parentGroup = parent?.Groups[group];
            if (parentGroup != null && !parentGroup.IsPrivate && parentGroup.SameValues(values, objects))
                return parentGroup;
            if (_initialGroups[group].SameValues(values, objects))
                return _initialGroups[group];
            StyleGroup previousGroup = previous?.Groups[group];
            if (previousGroup != null && !previousGroup.IsPrivate && previousGroup.SameValues(values, objects))
                return previousGroup;
            StyleGroup siblingGroup = _sibling?.Groups[group];
            if (siblingGroup != null && !siblingGroup.IsPrivate && siblingGroup.SameValues(values, objects))
                return siblingGroup;
            return NewGroup(group, anyObject);
        }

        // ---- var() ----

        /// <summary>
        /// The value with var() substituted from <paramref name="custom"/> and parsed by the property's grammar (a shorthand's
        /// text by the shorthand's, this longhand's part taken); invalid at computed-value time, it is unset (CSS Variables §3).
        /// </summary>
        /// <remarks>
        /// Typed where the declaration compiles (<see cref="Typed"/>, Performance-Plan.md P19). As text, cached by the
        /// declaration's and the custom properties' identities, which elements share, so a hit allocates nothing; on a miss,
        /// the parse (the expensive part) is cached by the substituted text, which repeats far more than the sets of custom
        /// properties it comes from.
        /// </remarks>
        private CssValue Substitute(CssProperty property, UnresolvedValue unresolved, CustomProperties custom, ComputedStyle previous)
        {
            PhaseStart start = PhaseStart.Now();
            _substitutions++;
            if (!UseTypedSubstitution || !Typed(property, unresolved, custom, previous, out CssValue value))
                value = Substituted(property, unresolved, custom);
            if (PerformanceDiagnostics.Enabled)
                _substitution = _substitution.Add(start);
            return value;
        }

        /// <summary>
        /// The value by its template (<see cref="VarTemplate"/>), allocating at most the value itself, and nothing when it equals
        /// <paramref name="previous"/>'s. False where the text path decides: a value that does not compile, or a custom property
        /// that is not one number, px length or angle, or a math function of them alone.
        /// </summary>
        private bool Typed(CssProperty property, UnresolvedValue unresolved, CustomProperties custom, ComputedStyle previous, out CssValue value)
        {
            value = default;
            VarTemplate template = unresolved.Template ??= VarTemplate.Compile(property, unresolved, _atoms);
            if (template == VarTemplate.None || template.Property != property)
                return false;
            VarSlot[] slots = template.Slots;
            if (_slotValues.Length < slots.Length)
            {
                _slotValues = new CalcResult[slots.Length * 2];
                _slotTexts = new string[slots.Length * 2];
            }
            for (int s = 0; s < slots.Length; s++)
            {
                string text = custom.Get(slots[s].Name) ?? slots[s].Fallback;
                if (text == null)
                {
                    value = CssValue.Unset;             // invalid at computed-value time, as Resolve finds it
                    TypedSubstitutions++;
                    return true;
                }
                if (ReferenceEquals(text, _slotTexts[s]))
                    continue;
                if (!Operand(text, out _slotValues[s]))
                {
                    _slotTexts[s] = null;
                    return false;
                }
                _slotTexts[s] = text;
            }
            if (_holeValues.Length < template.HoleCount)
                _holeValues = new CssValue[template.HoleCount * 2];
            // An animated style's own groups are rewritten in place (Animations' transform scratch): never handed on.
            CssValue present = previous != null && !previous.HasPrivateGroups ? previous[property] : default;
            value = template.Evaluate(_slotValues, _holeValues, present);
            TypedSubstitutions++;
            return true;
        }

        /// <summary>A custom property's text as a math operand's value; false when it is not one the template can take.</summary>
        private bool Operand(string text, out CalcResult value)
        {
            if (VarTemplate.ReadNumber(text, out value))
                return true;
            // Expressions (atan2(-1, 1)) and constants (pi) are few: their values kept by text.
            if (!_operands.TryGetValue(text, out CalcResult? known))
            {
                known = CssValueParser.ParseOperand(text, _atoms)?.Compute(CalcBasis.Ones, null);
                if (_operands.Count >= CacheCapacity)
                    _operands.Clear();
                _operands[text] = known;
            }
            value = known.GetValueOrDefault();
            return known.HasValue;
        }

        private CssValue Substituted(CssProperty property, UnresolvedValue unresolved, CustomProperties custom)
        {
            var key = new SubstitutionKey(unresolved, custom, property, _dark);
            if (_resolved.TryGetValue(key, out CssValue value))
                return value;
            string text = Resolve(unresolved.Text, custom, depth: 0);
            if (text == null)
                value = CssValue.Unset;
            else if (!_substituted.TryGetValue((unresolved, text, property, _dark), out value))
            {
                value = Parse(property, unresolved, text);
                if (_substituted.Count >= CacheCapacity)
                    _substituted.Clear();
                _substituted[(unresolved, text, property, _dark)] = value;
            }
            if (_resolved.Count >= CacheCapacity)
                _resolved.Clear();
            _resolved[key] = value;
            return value;
        }

        /// <summary>A var() substitution's inputs by identity: the declared value, the custom properties in effect, the longhand, the colour scheme.</summary>
        private readonly struct SubstitutionKey(UnresolvedValue unresolved, CustomProperties custom, CssProperty property, bool dark) : IEquatable<SubstitutionKey>
        {
            private readonly UnresolvedValue _unresolved = unresolved;
            private readonly CustomProperties _custom = custom;
            private readonly CssProperty _property = property;
            private readonly bool _dark = dark;

            public bool Equals(SubstitutionKey other)
                => ReferenceEquals(_unresolved, other._unresolved) && ReferenceEquals(_custom, other._custom) && _property == other._property && _dark == other._dark;

            public override bool Equals(object obj) => obj is SubstitutionKey other && Equals(other);

            public override int GetHashCode()
                => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_unresolved), System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_custom), _property, _dark);
        }

        private CssValue Parse(CssProperty property, UnresolvedValue unresolved, string text)
        {
            var diagnostics = new Diagnostics();
            string name = unresolved.Shorthand >= 0 ? CssProperties.ShorthandName(unresolved.Shorthand) : CssProperties.Name(property);
            (CssSyntax syntax, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations(name + ": " + text, "(var)", diagnostics);
            if (declarations.Length != 1)
                return CssValue.Unset;
            var parser = new CssValueParser(syntax, _atoms) { ForElement = true, Dark = _dark };
            if (unresolved.Shorthand < 0)
                return parser.ParseLonghand(property, declarations[0].ValueStart, declarations[0].ValueEnd, out CssValue value) && value.Kind != CssValueKind.Unresolved
                    ? value : CssValue.Unset;
            var expanded = new List<(CssProperty Property, CssValue Value)>();
            if (!parser.ParseShorthand(unresolved.Shorthand, declarations[0].ValueStart, declarations[0].ValueEnd, expanded))
                return CssValue.Unset;
            foreach ((CssProperty longhand, CssValue value) in expanded)
            {
                if (longhand == property)
                    return value;
            }
            return CssValue.Unset;
        }

        /// <summary>The text with every var(--name[, fallback]) replaced, recursively; null when a reference cannot be resolved or a cycle runs too deep.</summary>
        private string Resolve(string text, CustomProperties custom, int depth)
        {
            if (depth > 16)
                return null;
            int at = text.IndexOf("var(", StringComparison.OrdinalIgnoreCase);
            if (at < 0)
                return text;
            var builder = new StringBuilder();
            int position = 0;
            while (at >= 0)
            {
                builder.Append(text, position, at - position);
                int close = MatchingParenthesis(text, at + 3);
                if (close < 0)
                    return null;
                string inside = text.Substring(at + 4, close - at - 4);
                int comma = TopLevelComma(inside);
                string name = (comma < 0 ? inside : inside[..comma]).Trim();
                string fallback = comma < 0 ? null : inside[(comma + 1)..];
                string value = name.StartsWith("--", StringComparison.Ordinal) ? custom.Get(_atoms.Find(name)) : null;
                string replacement = value != null ? Resolve(value, custom, depth + 1) : fallback != null ? Resolve(fallback.Trim(), custom, depth + 1) : null;
                if (replacement == null)
                    return null;
                builder.Append(replacement);
                position = close + 1;
                at = text.IndexOf("var(", position, StringComparison.OrdinalIgnoreCase);
            }
            builder.Append(text, position, text.Length - position);
            return builder.ToString();
        }

        private static int MatchingParenthesis(string text, int open)
        {
            int depth = 0;
            for (int i = open; i < text.Length; i++)
            {
                if (text[i] == '(')
                    depth++;
                else if (text[i] == ')' && --depth == 0)
                    return i;
            }
            return -1;
        }

        private static int TopLevelComma(string text)
        {
            int depth = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '(')
                    depth++;
                else if (text[i] == ')')
                    depth--;
                else if (text[i] == ',' && depth == 0)
                    return i;
            }
            return -1;
        }

        // ---- the matched-properties cache's key ----

        /// <summary>
        /// The matched rules (by identity), the style attribute's shared declarations (by identity, none when empty), and what
        /// a style takes from its parent once inherit on a non-inherited property is excluded: the groups that inherit
        /// (<see cref="InheritingGroups"/>), the custom properties, and whether the box parent is a flex container (which
        /// blockifies its children; the parent's own box parent when the parent is <c>display: contents</c>). Equal groups are one object, so they compare by reference.
        /// </summary>
        /// <remarks>
        /// The parent's groups are held as its style's array, which a style never changes: an animated style's own groups,
        /// rewritten in place, are kept out of the cache (<see cref="KeyedGroupIsPrivate"/>).
        /// </remarks>
        private readonly struct CacheKey : IEquatable<CacheKey>
        {
            private readonly int[] _entries;
            private readonly int _offset, _count;
            private readonly CssDeclaration[] _inline;
            private readonly StyleGroup[] _parentGroups;
            private readonly CustomProperties _custom;
            private readonly bool _flexParent;
            private readonly int _hash;

            /// <summary>A key over <paramref name="scratch"/> (grown as needed), to look up with; <see cref="CopyTo"/> copies it to insert.</summary>
            public CacheKey(List<RuleEntry> matched, CssDeclaration[] inline, ComputedStyle parent, CustomProperties parentCustom, bool inFlex, int[] scratch)
            {
                _entries = scratch;
                _count = matched.Count;
                var hash = new HashCode();
                for (int i = 0; i < matched.Count; i++)
                {
                    _entries[i] = matched[i].Index;
                    hash.Add(_entries[i]);
                }
                _inline = inline.Length == 0 ? null : inline;       // an empty attribute's parse is an array of its own
                hash.Add(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_inline));
                _parentGroups = parent.Groups;
                foreach (int g in InheritingGroupIndices)
                    hash.Add(_parentGroups[g]);
                _custom = parentCustom;
                _flexParent = inFlex;
                hash.Add(_custom);
                hash.Add(_flexParent);
                _hash = hash.ToHashCode();
            }

            private CacheKey(CacheKey key, int[] entries, int offset)
            {
                this = key;
                _entries = entries;
                _offset = offset;
            }

            public int Count => _count;

            /// <summary>This key with its rule indices copied into <paramref name="entries"/> at <paramref name="offset"/>.</summary>
            public CacheKey CopyTo(int[] entries, int offset)
            {
                Entries.CopyTo(entries.AsSpan(offset));
                return new CacheKey(this, entries, offset);
            }

            private ReadOnlySpan<int> Entries => _entries.AsSpan(_offset, _count);

            public bool Equals(CacheKey other) => _hash == other._hash && SameInheritingGroups(other._parentGroups) && ReferenceEquals(_custom, other._custom)
                                                  && _flexParent == other._flexParent && ReferenceEquals(_inline, other._inline)
                                                  && Entries.SequenceEqual(other.Entries);

            private bool SameInheritingGroups(StyleGroup[] others)
            {
                foreach (int g in InheritingGroupIndices)
                {
                    if (!ReferenceEquals(_parentGroups[g], others[g]))
                        return false;
                }
                return true;
            }

            public override bool Equals(object obj) => obj is CacheKey other && Equals(other);

            public override int GetHashCode() => _hash;
        }
    }
}
