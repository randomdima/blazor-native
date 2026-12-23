using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;

namespace BlazorNative
{
    /// <summary>Where in a source (a markup file, a stylesheet) something was found; lines and columns count from 1.</summary>
    public readonly record struct SourceLocation(string Source, int Line, int Column)
    {
        public override string ToString() => $"{Source}:{Line}:{Column}";
    }

    public enum DiagnosticSeverity
    {
        /// <summary>Outside the supported subset or ignored, as CSS ignores what it does not understand; the rest still renders.</summary>
        Warning,

        /// <summary>The input is malformed; the strict parser stops (Design.md §3.5).</summary>
        Error,
    }

    public readonly record struct Diagnostic(DiagnosticSeverity Severity, SourceLocation Location, string Message)
    {
        /// <summary>How many more times the same message was reported for the same source, after <see cref="Location"/>.</summary>
        public int Repeats { get; init; }

        public override string ToString()
            => $"{Location}: {(Severity == DiagnosticSeverity.Error ? "error" : "warning")}: {Message}{(Repeats > 0 ? $" (and {Repeats} more times in this source)" : "")}";
    }

    /// <summary>
    /// The diagnostics of one document and its stylesheets, in the order found (UI-Engine-Plan.md §5): nothing
    /// unsupported or malformed is passed over silently.
    /// </summary>
    /// <remarks>
    /// Bounded (Memory-Plan.md ME3): a message reported again for the same source (its file or URL) is counted in its first
    /// entry's <see cref="Diagnostic.Repeats"/>, and past <see cref="MaxEntries"/> distinct entries the rest are only counted
    /// (<see cref="Dropped"/>). A message given as a format and its arguments is formatted when read. YouTube's sheets held
    /// 31,818 messages, 7.7 MB, for the document's life before, "'-webkit-box-orient' is not a property the engine
    /// supports" 2,793 times.
    /// </remarks>
    public sealed class Diagnostics
    {
        /// <summary>Distinct entries kept at most.</summary>
        public const int MaxEntries = 1000;

        private struct Entry
        {
            public DiagnosticSeverity Severity;
            public SourceLocation Location;
            public string Format;               // null: Argument0 is the message
            public string Argument0, Argument1;
            public int Repeats;
        }

        private readonly List<Entry> _items = new List<Entry>();
        private readonly Dictionary<(DiagnosticSeverity, string, string, string, string), int> _index = new Dictionary<(DiagnosticSeverity, string, string, string, string), int>();

        /// <summary>The distinct entries kept.</summary>
        public int Count => _items.Count;

        /// <summary>Every error reported, repeats and those past <see cref="MaxEntries"/> included.</summary>
        public int Errors { get; private set; }

        /// <summary>Reports of a new message past <see cref="MaxEntries"/>, not kept.</summary>
        public int Dropped { get; private set; }

        /// <summary>Every report, repeats and those dropped included: what grows whenever anything is reported.</summary>
        public int Reported { get; private set; }

        public Diagnostic this[int index] => ToDiagnostic(_items[index]);

        public void Warn(SourceLocation location, string message) => Add(DiagnosticSeverity.Warning, location, null, message, null, 1);

        /// <summary>A warning whose message is <paramref name="format"/> with its arguments (<c>{0}</c>, <c>{1}</c>), formatted when read.</summary>
        public void Warn(SourceLocation location, string format, string argument0, string argument1 = null)
            => Add(DiagnosticSeverity.Warning, location, format, argument0, argument1, 1);

        public void Error(SourceLocation location, string message)
        {
            Add(DiagnosticSeverity.Error, location, null, message, null, 1);
            Errors++;
        }

        /// <summary>What <paramref name="other"/> reported, after what this did (a sheet parsed on another thread's).</summary>
        public void AddRange(Diagnostics other)
        {
            foreach (Entry entry in other._items)
                Add(entry.Severity, entry.Location, entry.Format, entry.Argument0, entry.Argument1, entry.Repeats + 1);
            Errors += other.Errors;
            Dropped += other.Dropped;
        }

        private void Add(DiagnosticSeverity severity, SourceLocation location, string format, string argument0, string argument1, int times)
        {
            Reported += times;
            var key = (severity, location.Source, format, argument0, argument1);
            if (_index.TryGetValue(key, out int at))
            {
                CollectionsMarshal.AsSpan(_items)[at].Repeats += times;
                return;
            }
            if (_items.Count >= MaxEntries)
            {
                Dropped += times;
                return;
            }
            _index.Add(key, _items.Count);
            _items.Add(new Entry { Severity = severity, Location = location, Format = format, Argument0 = argument0, Argument1 = argument1, Repeats = times - 1 });
        }

        private static Diagnostic ToDiagnostic(in Entry entry)
        {
            string message = entry.Format == null ? entry.Argument0 : string.Format(CultureInfo.InvariantCulture, entry.Format, entry.Argument0, entry.Argument1);
            return new Diagnostic(entry.Severity, entry.Location, message) { Repeats = entry.Repeats };
        }

        public Enumerator GetEnumerator() => new Enumerator(this);

        public struct Enumerator
        {
            private readonly List<Entry> _items;
            private int _index;

            internal Enumerator(Diagnostics diagnostics) => (_items, _index) = (diagnostics._items, -1);

            public readonly Diagnostic Current => ToDiagnostic(_items[_index]);

            public bool MoveNext() => ++_index < _items.Count;
        }
    }
}
