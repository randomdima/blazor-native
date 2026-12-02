using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BlazorNative.Layout
{
    /// <summary>
    /// Values by text that layout works out again on every pass (a run's glyphs, a container's break opportunities), kept
    /// while passes use them (Performance-Plan.md P10). Past a limit (at first 16,384 entries), those that neither this pass
    /// nor the one before used are dropped, and the limit becomes twice what is left: a page whose passes use more texts
    /// than that keeps them all, where a cache that started again when full missed every one on every pass.
    /// </summary>
    /// <remarks>Values are shared by every pass that finds them, so they are never written once added.</remarks>
    internal sealed class TextCache<T>
    {
        private const int MinimumLimit = 16384;
        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();
        private int _limit = MinimumLimit;

        private struct Entry
        {
            public T Value;
            public int Pass;
        }

        /// <summary>The value for <paramref name="text"/>, stamped as used in <paramref name="pass"/>.</summary>
        public bool TryGet(ReadOnlySpan<char> text, int pass, out T value)
        {
            ref Entry entry = ref CollectionsMarshal.GetValueRefOrNullRef(_entries.GetAlternateLookup<ReadOnlySpan<char>>(), text);
            if (Unsafe.IsNullRef(ref entry))
            {
                value = default;
                return false;
            }
            entry.Pass = pass;
            value = entry.Value;
            return true;
        }

        public void Add(ReadOnlySpan<char> text, int pass, T value)
        {
            if (_entries.Count >= _limit)
                Sweep(pass);
            _entries.GetAlternateLookup<ReadOnlySpan<char>>()[text] = new Entry { Value = value, Pass = pass };
        }

        private void Sweep(int pass)
        {
            foreach (KeyValuePair<string, Entry> entry in _entries)
            {
                if (unchecked(pass - entry.Value.Pass) > 1)
                    _entries.Remove(entry.Key);
            }
            _limit = Math.Max(MinimumLimit, 2 * _entries.Count);
        }
    }
}
