using System;

namespace BlazorNative.Parsing
{
    /// <summary>HTML's named character references (generated: Entities.g.cs).</summary>
    internal static partial class Entities
    {
        /// <summary>The characters <paramref name="name"/> (without "&amp;" and ";") stands for, or null.</summary>
        public static string Find(ReadOnlySpan<char> name) => Find(Names, Values, name);

        /// <summary>
        /// The longest legacy reference (one HTML takes without ";") that <paramref name="name"/> starts with: its length,
        /// and its characters in <paramref name="value"/>; 0 for none.
        /// </summary>
        public static int FindLegacyPrefix(ReadOnlySpan<char> name, out string value)
        {
            for (int length = Math.Min(name.Length, LongestLegacyName); length >= 2; length--)
            {
                if ((value = Find(LegacyNames, LegacyValues, name[..length])) != null)
                    return length;
            }
            value = null;
            return 0;
        }

        private const int LongestLegacyName = 6;

        private static string Find(string[] names, string[] values, ReadOnlySpan<char> name)
        {
            int low = 0, high = names.Length - 1;
            while (low <= high)
            {
                int middle = (low + high) >>> 1;
                int order = names[middle].AsSpan().SequenceCompareTo(name);
                if (order == 0)
                    return values[middle];
                if (order < 0)
                    low = middle + 1;
                else
                    high = middle - 1;
            }
            return null;
        }
    }
}
