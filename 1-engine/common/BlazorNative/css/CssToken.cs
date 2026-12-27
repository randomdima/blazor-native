using System;

namespace BlazorNative.Css
{
    /// <summary>The tokens of CSS Syntax Level 3 §4.</summary>
    public enum CssTokenKind : byte
    {
        Ident,
        Function,
        AtKeyword,
        Hash,
        String,
        BadString,
        Url,
        BadUrl,
        Delim,
        Number,
        Percentage,
        Dimension,
        Whitespace,
        Cdo,
        Cdc,
        Colon,
        Semicolon,
        Comma,
        LeftSquare,
        RightSquare,
        LeftParenthesis,
        RightParenthesis,
        LeftBrace,
        RightBrace,
        EndOfFile,
    }

    /// <summary>
    /// A token: its kind, where it lies in the source, and its value. A name or string value is a span of the source
    /// (<see cref="ValueStart"/>, <see cref="ValueLength"/>) unless escapes had to be decoded, when it is <see cref="Decoded"/>.
    /// </summary>
    /// <remarks>
    /// Function tokens' values are the name without "("; at-keywords' without "@"; hashes' without "#"; dimensions' are
    /// their unit; numbers, percentages and dimensions carry <see cref="Number"/> (a percentage's as written, 50 for 50%).
    /// </remarks>
    public struct CssToken
    {
        public CssTokenKind Kind;

        /// <summary>A hash token that would be a valid identifier ("id" type): only those can be id selectors.</summary>
        public bool IsIdentifierHash;

        /// <summary>A number written without a fraction or exponent ("integer" type).</summary>
        public bool IsInteger;

        public char Delim;
        public int Start, Length;
        public int ValueStart, ValueLength;
        public string Decoded;
        public double Number;

        public readonly ReadOnlySpan<char> Value(string source) => Decoded ?? source.AsSpan(ValueStart, ValueLength);

        public readonly bool Is(CssTokenKind kind, string source, string value)
            => Kind == kind && Value(source).Equals(value, StringComparison.OrdinalIgnoreCase);
    }
}

namespace BlazorNative.Css
{
    /// <summary>
    /// A text's tokens, in chunks of 2,048 (80 KB) so that none lands on the large object heap (Memory-Plan.md ME9): one
    /// array for YouTube's 3.86 M-character sheet was 24 MB, its growth another 36, garbage after the parse that only a
    /// full collection takes. The first chunk starts small and doubles, for a style attribute's few tokens. Indexed as an
    /// array; tokens are only appended.
    /// </summary>
    public sealed class CssTokens
    {
        private const int Shift = 11, ChunkLength = 1 << Shift, Mask = ChunkLength - 1;

        private CssToken[][] _chunks = new CssToken[4][];

        public int Length { get; private set; }

        public ref CssToken this[int index]
        {
            get
            {
                if ((uint)index >= (uint)Length)
                    throw new System.IndexOutOfRangeException();
                return ref _chunks[index >> Shift][index & Mask];
            }
        }

        /// <summary>The tokens copied out, for tests and tools.</summary>
        public CssToken[] ToArray()
        {
            var tokens = new CssToken[Length];
            for (int i = 0; i < Length; i++)
                tokens[i] = this[i];
            return tokens;
        }

        internal void Add(in CssToken token)
        {
            int chunk = Length >> Shift;
            if (chunk == _chunks.Length)
                System.Array.Resize(ref _chunks, 2 * _chunks.Length);
            CssToken[] items = _chunks[chunk] ??= new CssToken[Length == 0 ? 16 : ChunkLength];
            if ((Length & Mask) == items.Length)
                System.Array.Resize(ref _chunks[chunk], 2 * items.Length);
            _chunks[chunk][Length & Mask] = token;
            Length++;
        }
    }
}
