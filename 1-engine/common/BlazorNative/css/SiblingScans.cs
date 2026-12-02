using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BlazorNative.Dom;

namespace BlazorNative.Css
{
    /// <summary>
    /// What a style pass found matching a parent's children for a selector (Tech-Debt S56): for a compound left of
    /// <c>~</c>, whether a child before the one asked last matches it; for an nth's <c>of S</c>, how many children before
    /// (or after) it match S. A later child's answer carries that one's forward over the children between, so matching
    /// every child of a long list in order tries each once per selector, not each earlier one for every child. Asked out
    /// of order, a parent's answers come from a scan by position instead: the first child matching, or how many match up
    /// to each position from the first or the last.
    /// </summary>
    /// <remarks>
    /// Valid only while no class, id, attribute, state or child changes: the style engine begins it before a pass and ends
    /// it after, and so does the marking of siblings by their targets (<c>StyleInvalidation</c>); outside those, matching
    /// walks. Slots and counts are kept from pass to pass, so a pass allocates nothing once they have grown.
    /// </remarks>
    internal sealed class SiblingScans
    {
        internal struct Scan
        {
            /// <summary>The child asked last, and its answer: 1 or 0 for a <c>~</c>, the count for an <c>of S</c>.</summary>
            public Element Asked;
            public int Answer;

            /// <summary>A child before <see cref="Asked"/> was asked: answered from the scan by position from then on.</summary>
            public bool ByPosition;

            /// <summary>The scan by position: the children up to <see cref="Scanned"/> (counted from its end) have been tried, the last of them <see cref="Last"/>.</summary>
            public Element Last;
            public int Scanned;

            /// <summary>For a <c>~</c>: the position of the first child matching, 0 while none of those scanned does.</summary>
            public int Found;

            public int Version;
        }

        private readonly Dictionary<(object Rule, int Part, ParentNode Parent), int> _slots = new Dictionary<(object, int, ParentNode), int>();
        private Scan[] _scans = new Scan[16];
        private int[][] _counts = new int[16][];
        private int _used;

        public bool Active { get; private set; }

        /// <summary>Siblings matched against a <c>~</c>'s left compound or an <c>of S</c>, scanned or walked, in or out of a pass; counted with <see cref="PerformanceDiagnostics"/> on.</summary>
        public long Tried;

        public void Begin() => Active = true;

        /// <summary>Ends the pass, dropping what it held of the document.</summary>
        public void End()
        {
            Active = false;
            if (_used == 0)
                return;
            _slots.Clear();
            Array.Clear(_scans, 0, _used);
            _used = 0;
        }

        /// <summary>The slot of <paramref name="rule"/>'s scan <paramref name="part"/> under <paramref name="parent"/>, empty if new or its children changed.</summary>
        public int Find(object rule, int part, ParentNode parent)
        {
            ref int slot = ref CollectionsMarshal.GetValueRefOrAddDefault(_slots, (rule, part, parent), out bool exists);
            if (!exists)
            {
                if (_used == _scans.Length)
                {
                    Array.Resize(ref _scans, _used * 2);
                    Array.Resize(ref _counts, _used * 2);
                }
                slot = _used++;
            }
            ref Scan scan = ref _scans[slot];
            if (!exists || scan.Version != parent.ChildrenVersion)
                scan = new Scan { Version = parent.ChildrenVersion };
            return slot;
        }

        /// <summary>The scan in <paramref name="slot"/>; not to be held across matching, which may add slots.</summary>
        public ref Scan this[int slot] => ref _scans[slot];

        /// <summary>The counts of <paramref name="slot"/>'s scan, by position, with room for <paramref name="length"/>.</summary>
        public int[] Counts(int slot, int length)
        {
            ref int[] counts = ref _counts[slot];
            if (counts == null || counts.Length < length)
                Array.Resize(ref counts, Math.Max(length, (counts?.Length ?? 0) * 2));
            return counts;
        }
    }
}
