using System;
using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Style
{
    /// <summary>
    /// One group's computed values (UI-Engine-Plan.md §4.5, U1.10): immutable, so elements whose values agree share one
    /// group, and an element that changes none of an inherited group shares its parent's. Values are compact (8 bytes);
    /// the objects of those that have one (font lists, gradients) sit beside them, null when none does.
    /// </summary>
    public sealed class StyleGroup
    {
        internal StyleGroup(CompactValue[] values, object[] objects, bool isPrivate = false)
        {
            Values = values;
            Objects = objects;
            IsPrivate = isPrivate;
        }

        internal CompactValue[] Values { get; }
        internal object[] Objects { get; }

        /// <summary>
        /// An animated style's own group (<see cref="ComputedStyle.PrivateCopy"/>), rewritten in place each frame: never
        /// shared into another style by value, nor keyed on by reference (S52, Performance-Plan.md P2).
        /// </summary>
        internal bool IsPrivate { get; }

        internal CssValue Get(int slot) => Values[slot].ToCssValue(Objects?[slot]);

        /// <summary>Equal values: a memory compare, then the objects (font lists by their families, others by equality).</summary>
        internal bool SameValues(ReadOnlySpan<CompactValue> values, ReadOnlySpan<object> objects)
        {
            if (!System.Runtime.InteropServices.MemoryMarshal.AsBytes(Values.AsSpan()).SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values)))
                return false;
            object[] own = Objects;
            for (int i = 0; i < objects.Length; i++)
            {
                if (!SameObject(own?[i], objects[i]))
                    return false;
            }
            return true;
        }

        /// <summary>Whether this group and <paramref name="other"/> hold equal values at <paramref name="slot"/>.</summary>
        internal bool SameSlot(StyleGroup other, int slot)
            => System.Runtime.InteropServices.MemoryMarshal.Cast<CompactValue, ulong>(Values)[slot]
               == System.Runtime.InteropServices.MemoryMarshal.Cast<CompactValue, ulong>(other.Values)[slot]
               && SameObject(Objects?[slot], other.Objects?[slot]);

        private static bool SameObject(object mine, object theirs)
            => ReferenceEquals(mine, theirs) || (mine is FontFamily[] a && theirs is FontFamily[] b ? a.AsSpan().SequenceEqual(b) : Equals(mine, theirs));
    }

    /// <summary>What a restyle changed, and so which stages must run again (Interaction-Plan.md §3.1, §4.2).</summary>
    public enum StyleChange : byte
    {
        None,

        /// <summary>
        /// Only <c>transform</c> and <c>transform-origin</c>, with a transform before and after: the display list stands but for
        /// its matrices (Performance-Plan.md P18).
        /// </summary>
        Transform,

        /// <summary>Only properties marked "paint" in properties.txt: layout's results stand.</summary>
        Paint,

        Layout,
    }

    /// <summary>
    /// Whether a restyled element is rendered: an element whose own or an ancestor's display is none has no box, and runs
    /// no animation or transition (CSS Animations 1 §3, CSS Transitions 1 §3).
    /// </summary>
    [Flags]
    public enum Unrendered : byte
    {
        None = 0,

        /// <summary>Its own or an ancestor's display is none after this restyle.</summary>
        Now = 1,

        /// <summary>Its own or an ancestor's display was none before this restyle.</summary>
        Before = 2,
    }

    /// <summary>An element's restyle: its style before and after, the cascade's both, and whether it is rendered.</summary>
    public delegate void RestyledHandler(Element element, ComputedStyle before, ComputedStyle after, Unrendered unrendered);

    /// <summary>
    /// The custom properties in effect on an element, inherited down the tree: immutable. An element that declares its own
    /// gets a layer of them, sorted by name atom, over the set it inherits, so a change of an ancestor's set gives it a new
    /// layer over the same arrays rather than a merged copy (Tech-Debt S60).
    /// </summary>
    /// <remarks>
    /// Caches key on identity: a set is a new object whenever what it reads through may differ. A null value is a property
    /// made invalid (<c>initial</c>), hiding what it inherits.
    /// </remarks>
    public sealed class CustomProperties
    {
        /// <summary>Layers past this depth are merged into one, so a lookup reads a few small arrays at most.</summary>
        internal const int MaxDepth = 8;

        public static readonly CustomProperties Empty = new CustomProperties([], [], null, 0, merged: true);

        private readonly int[] _names;                  // this layer's, or all of the set's when merged
        private readonly string[] _values;
        private readonly int _depth;
        private readonly bool _merged;

        private CustomProperties(int[] names, string[] values, CustomProperties over, int depth, bool merged)
        {
            _names = names;
            _values = values;
            Over = over;
            _depth = depth;
            _merged = merged;
        }

        /// <summary>
        /// <paramref name="names"/> with <paramref name="values"/> (kept, not copied) over <paramref name="inherited"/>, or past
        /// <see cref="MaxDepth"/> over a merged copy of it.
        /// </summary>
        internal static CustomProperties Layer(int[] names, string[] values, CustomProperties inherited)
        {
            CustomProperties under = inherited._depth < MaxDepth ? inherited : Merged(inherited);
            return new CustomProperties(names, values, under, under._depth + 1, merged: false);
        }

        private static CustomProperties Merged(CustomProperties set)
        {
            var merged = new System.Collections.Generic.SortedDictionary<int, string>();
            set.CollectInto(merged);
            var names = new int[merged.Count];
            var values = new string[merged.Count];
            merged.Keys.CopyTo(names, 0);
            merged.Values.CopyTo(values, 0);
            return new CustomProperties(names, values, set, 1, merged: true);
        }

        /// <summary>The set under this layer: the one it inherits, or a merged copy of it; null for <see cref="Empty"/>.</summary>
        internal CustomProperties Over { get; }

        /// <summary>Whether this is a layer over <paramref name="inherited"/>, or over a merged copy of it.</summary>
        internal bool IsOver(CustomProperties inherited) => !_merged && (Over == inherited || Over._merged && Over.Over == inherited);

        /// <summary>What the element declared itself, sorted by name atom.</summary>
        internal int[] OwnNames => _names;
        internal string[] OwnValues => _values;

        /// <summary>The value of the custom property <paramref name="name"/>, or null when it is not set (or was invalid).</summary>
        public string Get(int name)
        {
            for (CustomProperties layer = this; layer != null; layer = layer._merged ? null : layer.Over)
            {
                int[] names = layer._names;
                if (names.Length > 16)
                {
                    int index = Array.BinarySearch(names, name);
                    if (index >= 0)
                        return layer._values[index];
                    continue;
                }
                for (int i = 0; i < names.Length && names[i] <= name; i++)
                {
                    if (names[i] == name)
                        return layer._values[i];
                }
            }
            return null;
        }

        /// <summary>Whether this is a layer of <paramref name="names"/> with <paramref name="values"/>, not merged.</summary>
        internal bool OwnSameAs(ReadOnlySpan<int> names, ReadOnlySpan<string> values)
        {
            if (_merged || !names.SequenceEqual(_names))
                return false;
            for (int i = 0; i < values.Length; i++)
            {
                if (!string.Equals(values[i], _values[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        /// <summary>Whether both give every property the same value, however layered: for tests and cold paths.</summary>
        public bool Equivalent(CustomProperties other)
        {
            if (ReferenceEquals(this, other))
                return true;
            var mine = new System.Collections.Generic.SortedDictionary<int, string>();
            var theirs = new System.Collections.Generic.SortedDictionary<int, string>();
            CollectInto(mine);
            other.CollectInto(theirs);
            if (mine.Count != theirs.Count)
                return false;
            foreach ((int name, string value) in mine)
            {
                if (!theirs.TryGetValue(name, out string their) || !string.Equals(value, their, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        /// <summary>Every property set, the nearest layer's value winning; invalid ones left out.</summary>
        private void CollectInto(System.Collections.Generic.SortedDictionary<int, string> into)
        {
            if (!_merged)
                Over.CollectInto(into);
            for (int i = 0; i < _names.Length; i++)
            {
                if (_values[i] != null)
                    into[_names[i]] = _values[i];
                else
                    into.Remove(_names[i]);
            }
        }
    }

    /// <summary>
    /// An element's computed style: one <see cref="StyleGroup"/> per <see cref="CssGroup"/>. Lengths are in px, colours
    /// resolved, keywords kept; percentages stay for layout to resolve (§4.5). The custom properties are the element's
    /// (<see cref="Dom.Element.CustomProperties"/>), not the style's, so elements whose values agree share one style
    /// whatever custom properties brought them (Tech-Debt S60).
    /// </summary>
    public sealed partial class ComputedStyle
    {
        internal ComputedStyle(StyleGroup[] groups, bool takesParentsNonInherited, bool hasPrivateGroups = false, bool readsCustom = false)
        {
            Groups = groups;
            TakesParentsNonInherited = takesParentsNonInherited;
            HasPrivateGroups = hasPrivateGroups;
            ReadsCustom = readsCustom;
        }

        internal StyleGroup[] Groups { get; }

        /// <summary>
        /// A non-inherited property took its parent's value (<c>inherit</c>): a change to any of the parent's groups restyles
        /// the element, not only one to the groups that inherit (Performance-Plan.md P3).
        /// </summary>
        internal bool TakesParentsNonInherited { get; }

        /// <summary>Made by <see cref="PrivateCopy"/>: an animated element's shown style, whose own groups change in place.</summary>
        internal bool HasPrivateGroups { get; }

        /// <summary>A generated style read a custom property (a var()): a change of its element's alone may change it.</summary>
        internal bool ReadsCustom { get; }

        /// <summary>A computed value as a <see cref="CssValue"/>: for tests and cold paths; hot ones read the typed accessors (ComputedStyle.g.cs).</summary>
        public CssValue this[CssProperty property] => Groups[(int)CssProperties.Group(property)].Get(CssProperties.Slot(property));

        public StyleGroup Group(CssGroup group) => Groups[(int)group];

        /// <summary>display: flex or inline-flex, which blockifies its children (CSS Display §2.7).</summary>
        public bool IsFlexContainer => Display.Keyword is CssKeywords.Flex or CssKeywords.InlineFlex;

        /// <summary>display: grid or inline-grid (CSS Grid 2, Web-Pages-Plan.md WE16).</summary>
        public bool IsGridContainer => Display.Keyword is CssKeywords.Grid or CssKeywords.InlineGrid;

        /// <summary>A flex or grid container: its children are items, blockified, each its own formatting context.</summary>
        public bool MakesItems => IsFlexContainer || IsGridContainer;

        /// <summary>
        /// A copy whose groups in <paramref name="groups"/> (a bit per <see cref="CssGroup"/>) are its own, for an animation
        /// to write its values into each frame without touching the shared ones (Interaction-Plan.md U3.6).
        /// </summary>
        internal ComputedStyle PrivateCopy(ulong groups)
        {
            var copied = (StyleGroup[])Groups.Clone();
            for (int g = 0; g < copied.Length; g++)
            {
                if ((groups >> g & 1) != 0)
                {
                    // Objects always: a frame may write a value with one (a gradient) into a group that had none.
                    object[] objects = (object[])copied[g].Objects?.Clone() ?? new object[copied[g].Values.Length];
                    copied[g] = new StyleGroup((CompactValue[])copied[g].Values.Clone(), objects, isPrivate: true);
                }
            }
            return new ComputedStyle(copied, TakesParentsNonInherited, hasPrivateGroups: true, ReadsCustom);
        }

        /// <summary>Writes a value into a group made private by <see cref="PrivateCopy"/>; true when that changed it.</summary>
        internal bool Write(CssProperty property, CssValue value)
        {
            StyleGroup group = Groups[(int)CssProperties.Group(property)];
            int slot = CssProperties.Slot(property);
            var compact = new CompactValue(value);
            if (group.Values[slot].Equals(compact) && Equals(group.Objects?[slot], value.Data))
                return false;
            group.Values[slot] = compact;
            if (group.Objects != null)
                group.Objects[slot] = value.Data;
            return true;
        }

        /// <summary>What going from <paramref name="before"/> (null: no style yet) to <paramref name="after"/> needs: groups shared by reference are equal.</summary>
        public static StyleChange Compare(ComputedStyle before, ComputedStyle after)
        {
            if (before == null)
                return StyleChange.Layout;
            if (ReferenceEquals(before, after))
                return StyleChange.None;
            StyleChange change = StyleChange.None;
            bool besidesTransform = false;
            for (int group = 0; group < after.Groups.Length; group++)
            {
                StyleGroup old = before.Groups[group], current = after.Groups[group];
                if (ReferenceEquals(old, current))
                    continue;
                ulong paintOnly = CssProperties.PaintOnlyMask((CssGroup)group), transform = TransformSlots(group);
                for (int slot = 0; slot < current.Values.Length; slot++)
                {
                    if (old.SameSlot(current, slot))
                        continue;
                    if ((paintOnly >> slot & 1) == 0)
                        return StyleChange.Layout;
                    besidesTransform |= (transform >> slot & 1) == 0;
                    change = StyleChange.Paint;
                }
            }
            // To or from none makes or loses a stacking context: paint.
            if (change == StyleChange.Paint && !besidesTransform
                && before.Transform.Kind == CssValueKind.Transform && after.Transform.Kind == CssValueKind.Transform)
                return StyleChange.Transform;
            return change;
        }

        private static readonly int TransformGroup = (int)CssProperties.Group(CssProperty.Transform);
        private static readonly ulong TransformMask = 1UL << CssProperties.Slot(CssProperty.Transform) | 1UL << CssProperties.Slot(CssProperty.TransformOrigin);

        /// <summary>A bit per slot of group <paramref name="group"/> holding <c>transform</c> or <c>transform-origin</c>.</summary>
        private static ulong TransformSlots(int group) => group == TransformGroup ? TransformMask : 0;
    }
}
