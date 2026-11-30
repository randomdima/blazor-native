using System;
using BlazorNative.Css;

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

    /// <summary>The custom properties in effect on an element, inherited down the tree: immutable, sorted by name atom.</summary>
    public sealed class CustomProperties
    {
        public static readonly CustomProperties Empty = new CustomProperties([], []);

        private readonly int[] _names;
        private readonly string[] _values;

        internal CustomProperties(int[] names, string[] values)
        {
            _names = names;
            _values = values;
        }

        public int Count => _names.Length;

        /// <summary>The value of the custom property <paramref name="name"/>, or null when it is not set (or was invalid).</summary>
        public string Get(int name)
        {
            int index = Array.BinarySearch(_names, name);
            return index >= 0 ? _values[index] : null;
        }

        internal ReadOnlySpan<int> Names => _names;
        internal ReadOnlySpan<string> Values => _values;

        /// <summary>Whether these are exactly <paramref name="names"/> with <paramref name="values"/>.</summary>
        internal bool SameAs(ReadOnlySpan<int> names, ReadOnlySpan<string> values)
        {
            if (!names.SequenceEqual(_names))
                return false;
            for (int i = 0; i < values.Length; i++)
            {
                if (!string.Equals(values[i], _values[i], StringComparison.Ordinal))
                    return false;
            }
            return true;
        }
    }

    /// <summary>
    /// An element's computed style: one <see cref="StyleGroup"/> per <see cref="CssGroup"/>, and its custom properties.
    /// Lengths are in px, colours resolved, keywords kept; percentages stay for layout to resolve (§4.5).
    /// </summary>
    public sealed partial class ComputedStyle
    {
        internal ComputedStyle(StyleGroup[] groups, CustomProperties custom, bool takesParentsNonInherited, bool hasPrivateGroups = false)
        {
            Groups = groups;
            Custom = custom;
            TakesParentsNonInherited = takesParentsNonInherited;
            HasPrivateGroups = hasPrivateGroups;
        }

        internal StyleGroup[] Groups { get; }

        /// <summary>
        /// A non-inherited property took its parent's value (<c>inherit</c>): a change to any of the parent's groups restyles
        /// the element, not only one to the groups that inherit (Performance-Plan.md P3).
        /// </summary>
        internal bool TakesParentsNonInherited { get; }

        /// <summary>Made by <see cref="PrivateCopy"/>: an animated element's shown style, whose own groups change in place.</summary>
        internal bool HasPrivateGroups { get; }

        public CustomProperties Custom { get; }

        /// <summary>A computed value as a <see cref="CssValue"/>: for tests and cold paths; hot ones read the typed accessors (ComputedStyle.g.cs).</summary>
        public CssValue this[CssProperty property] => Groups[(int)CssProperties.Group(property)].Get(CssProperties.Slot(property));

        public StyleGroup Group(CssGroup group) => Groups[(int)group];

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
            return new ComputedStyle(copied, Custom, TakesParentsNonInherited, hasPrivateGroups: true);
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
