using System;
using System.Collections.Generic;

namespace BlazorNative.Layout
{
    /// <summary>How often one box was laid out, measured or queued in a pass, summed over the boxes that were: how many, the most for one, how many more than once.</summary>
    public readonly record struct PerBoxCounts(int Boxes, int Total, int Most, int Repeated);

    /// <summary>
    /// What the last layout pass did, for measuring (Performance-Plan.md P0). Kept only with <see cref="PerformanceDiagnostics"/>
    /// on, else all 0: the totals cost an increment each; <see cref="PerBox"/> also counts each box apart, which costs a
    /// dictionary entry per box and is for a measurement's extra pass only.
    /// </summary>
    public sealed class LayoutCounters
    {
        private Dictionary<LayoutBox, (int Layouts, int Measures, int Deferrals)> _perBox;

        /// <summary>Counts each box apart from the next pass on; off by default.</summary>
        public bool PerBox
        {
            get => _perBox != null;
            set => _perBox = value ? _perBox ?? new Dictionary<LayoutBox, (int, int, int)>() : null;
        }

        /// <summary>Boxes in the tree, the root's included.</summary>
        public int Boxes { get; private set; }

        /// <summary>Text boxes of collapsible white space alone that were made and then dropped, as runs between blocks or a container's only content.</summary>
        public int WhitespaceDropped { get; private set; }

        /// <summary>Block-level boxes' content laid out (<see cref="BlockLayout.Layout"/> and <see cref="BlockLayout.LayoutAt"/>), each box's every time; a memoised repeat (<see cref="LayoutEngine.UseMemoisation"/>) is not one.</summary>
        public int Layouts { get; private set; }

        /// <summary>Intrinsic-width measurements (<see cref="BlockLayout.IntrinsicContentWidths"/>), recursive ones included; a memoised one is not counted.</summary>
        public int Measures { get; private set; }

        /// <summary>Out-of-flow boxes queued for layout after flow, each once a pass when memoised.</summary>
        public int Deferrals { get; private set; }

        /// <summary>Bytes allocated on this thread building the box tree: boxes, their child lists, the builder's runs.</summary>
        public long BuildBytes { get; private set; }

        /// <summary>Bytes allocated laying the tree out (flow and out-of-flow): fragments, pieces, inline and flex scratch.</summary>
        public long FlowBytes { get; private set; }

        /// <summary>Bytes allocated placing it in the page: the element and fragment maps, fragments copied into page coordinates.</summary>
        public long PlaceBytes { get; private set; }

        /// <summary>With <see cref="PerBox"/> on: the fragment, piece and ellipsis lists boxes made, and how many stayed empty.</summary>
        public int ListsMade { get; private set; }

        public int ListsEmpty { get; private set; }

        /// <summary>With <see cref="PerBox"/> on: the text fragments laid out, each also copied into page coordinates.</summary>
        public int TextFragments { get; private set; }

        /// <summary>Per box, with <see cref="PerBox"/> on: its layouts; default otherwise.</summary>
        public PerBoxCounts LayoutsPerBox => Summarise(c => c.Layouts);

        public PerBoxCounts MeasuresPerBox => Summarise(c => c.Measures);

        public PerBoxCounts DeferralsPerBox => Summarise(c => c.Deferrals);

        internal void Reset()
        {
            Boxes = WhitespaceDropped = Layouts = Measures = Deferrals = 0;
            BuildBytes = FlowBytes = PlaceBytes = 0;
            ListsMade = ListsEmpty = TextFragments = 0;
            _perBox?.Clear();
        }

        internal void Allocated(long build, long flow, long place) => (BuildBytes, FlowBytes, PlaceBytes) = (build, flow, place);

        internal void Adopted()
        {
            if (PerformanceDiagnostics.Enabled)
                Boxes++;
        }

        /// <summary>With <see cref="PerBox"/> on, counts the laid-out tree's lists and fragments.</summary>
        internal void CountLists(LayoutBox box)
        {
            if (_perBox == null)
                return;
            (int made, int empty, int fragments) = box.LazyLists();
            ListsMade += made;
            ListsEmpty += empty;
            if (box.Kind == BoxKind.Text)
                TextFragments += fragments;
            foreach (LayoutBox child in box.Children)
                CountLists(child);
        }

        internal void Dropped(int boxes)
        {
            if (PerformanceDiagnostics.Enabled)
                WhitespaceDropped += boxes;
        }

        internal void LaidOut(LayoutBox box)
        {
            if (!PerformanceDiagnostics.Enabled)
                return;
            Layouts++;
            if (_perBox != null)
            {
                _perBox.TryGetValue(box, out var c);
                _perBox[box] = c with { Layouts = c.Layouts + 1 };
            }
        }

        internal void Measured(LayoutBox box)
        {
            if (!PerformanceDiagnostics.Enabled)
                return;
            Measures++;
            if (_perBox != null)
            {
                _perBox.TryGetValue(box, out var c);
                _perBox[box] = c with { Measures = c.Measures + 1 };
            }
        }

        internal void Deferred(LayoutBox box)
        {
            if (!PerformanceDiagnostics.Enabled)
                return;
            Deferrals++;
            if (_perBox != null)
            {
                _perBox.TryGetValue(box, out var c);
                _perBox[box] = c with { Deferrals = c.Deferrals + 1 };
            }
        }

        private PerBoxCounts Summarise(Func<(int Layouts, int Measures, int Deferrals), int> count)
        {
            if (_perBox == null)
                return default;
            int boxes = 0, total = 0, most = 0, repeated = 0;
            foreach (var c in _perBox.Values)
            {
                int n = count(c);
                if (n == 0)
                    continue;
                boxes++;
                total += n;
                most = Math.Max(most, n);
                if (n > 1)
                    repeated++;
            }
            return new PerBoxCounts(boxes, total, most, repeated);
        }
    }
}
