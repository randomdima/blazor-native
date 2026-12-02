using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace BlazorNative.Generators
{
    /// <summary>The data files the generators read: AdditionalFiles, found by name, and their errors.</summary>
    internal static class DataFiles
    {
        private static readonly DiagnosticDescriptor s_badData = new(
            "BN0001", "Bad generator data", "{0}", "BlazorNative.Generators", DiagnosticSeverity.Error, isEnabledByDefault: true);

        /// <summary>
        /// The AdditionalFiles named <paramref name="fileName"/>, as path and text: plain strings, so the pipeline compares them by
        /// value and a step after it runs only when the file changes.
        /// </summary>
        public static IncrementalValuesProvider<(string Path, string Text)> Named(IncrementalGeneratorInitializationContext context, string fileName) =>
            context.AdditionalTextsProvider
                .Where(file => Path.GetFileName(file.Path) == fileName)
                .Select((file, cancellation) => (file.Path, file.GetText(cancellation)?.ToString() ?? ""));

        public static string[] Lines(string text) => text.Replace("\r\n", "\n").Split('\n');

        public static string[] Words(string text) => text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

        public static Diagnostic Error(string path, int line, string message)
        {
            var at = new LinePosition(Math.Max(line - 1, 0), 0);
            return Diagnostic.Create(s_badData, Location.Create(path, default, new LinePositionSpan(at, at)), message);
        }

        /// <summary>The generated file's text: its lines joined by '\n', ending with one.</summary>
        public static string Source(List<string> lines) => string.Join("\n", lines.Concat(new[] { "" }));
    }

    /// <summary>An array compared by its elements, so it can be a value in an incremental pipeline.</summary>
    internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>> where T : IEquatable<T>
    {
        private readonly T[] _items;

        public EquatableArray(T[] items) => _items = items;

        public T[] Items => _items ?? Array.Empty<T>();

        public bool Equals(EquatableArray<T> other) => Items.SequenceEqual(other.Items);

        public override bool Equals(object obj) => obj is EquatableArray<T> other && Equals(other);

        public override int GetHashCode()
        {
            int hash = 17;
            foreach (T item in Items)
                hash = hash * 31 + (item?.GetHashCode() ?? 0);
            return hash;
        }
    }
}
