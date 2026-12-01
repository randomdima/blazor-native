using System;
using System.Diagnostics;

namespace BlazorNative.Style
{
    /// <summary>One phase's cost summed over its runs: its time in <see cref="Stopwatch"/> ticks, its bytes allocated on this thread, its runs.</summary>
    public readonly record struct PhaseCost(long Ticks, long Bytes, int Count)
    {
        public double Milliseconds => Ticks * 1000.0 / Stopwatch.Frequency;

        public static PhaseCost operator -(PhaseCost a, PhaseCost b) => new PhaseCost(a.Ticks - b.Ticks, a.Bytes - b.Bytes, a.Count - b.Count);

        public static PhaseCost operator +(PhaseCost a, PhaseCost b) => new PhaseCost(a.Ticks + b.Ticks, a.Bytes + b.Bytes, a.Count + b.Count);

        internal PhaseCost Add(PhaseStart start)
            => new PhaseCost(Ticks + Stopwatch.GetTimestamp() - start.Timestamp, Bytes + GC.GetAllocatedBytesForCurrentThread() - start.Allocated, Count + 1);
    }

    /// <summary>Where a phase started: the clock and this thread's allocations; empty without <see cref="PerformanceDiagnostics"/>.</summary>
    internal readonly record struct PhaseStart(long Timestamp, long Allocated)
    {
        public static PhaseStart Now() => PerformanceDiagnostics.Enabled ? new PhaseStart(Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread()) : default;
    }

    /// <summary>
    /// Where restyling goes (Performance-Plan.md P17), summed since the engine started, for the element, <c>::before</c>,
    /// <c>::after</c> and marker styles alike: matching rules; parsing style attributes whose text changed to one not
    /// parsed before (P21); the cascade of declared values; merging custom properties; computing values, which includes
    /// substituting var(), also given alone.
    /// A reader takes the difference of two readings (<see cref="StyleEngine.Phases"/>).
    /// </summary>
    /// <remarks>
    /// Kept only with <see cref="PerformanceDiagnostics"/> on, else all 0. Each phase's time includes its own clock reads,
    /// two a run: about 4% of a restyle of many small elements (P17), which the <c>Perf</c> target with
    /// <c>-p:PerfDiagnostics=0</c> shows.
    /// </remarks>
    public readonly record struct StylePhases(PhaseCost Matching, PhaseCost AttributeParsing, PhaseCost Cascade, PhaseCost CustomProperties,
        PhaseCost Values, PhaseCost Substitution)
    {
        public static StylePhases operator -(StylePhases a, StylePhases b)
            => new StylePhases(a.Matching - b.Matching, a.AttributeParsing - b.AttributeParsing, a.Cascade - b.Cascade, a.CustomProperties - b.CustomProperties,
                a.Values - b.Values, a.Substitution - b.Substitution);

        public static StylePhases operator +(StylePhases a, StylePhases b)
            => new StylePhases(a.Matching + b.Matching, a.AttributeParsing + b.AttributeParsing, a.Cascade + b.Cascade, a.CustomProperties + b.CustomProperties,
                a.Values + b.Values, a.Substitution + b.Substitution);
    }
}
