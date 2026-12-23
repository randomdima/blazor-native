using System;

namespace BlazorNative.Html
{
    internal enum HtmlTokenKind : byte
    {
        Character,
        StartTag,
        EndTag,
        Comment,
        Doctype,
        EndOfFile,
    }

    /// <summary>
    /// The tokenizer's one token, refilled by each <see cref="HtmlTokenizer.Next"/> (WHATWG HTML §13.2.5): nothing is
    /// allocated per token but the strings the tree keeps.
    /// </summary>
    /// <remarks>
    /// A character token is a run of characters, not one, viewed in the tokenizer's buffer (<see cref="Text"/>) until the
    /// next token: the tree builder takes what it keeps. A U+0000 the data state passes on comes alone in a run of its own,
    /// since each insertion mode treats it differently.
    /// </remarks>
    internal sealed class HtmlToken
    {
        public HtmlTokenKind Kind;

        /// <summary>A tag's name as an atom of the document's table, lower case.</summary>
        public int Name;

        public bool SelfClosing;

        public int AttributeCount;
        public int[] AttributeNames = new int[8];
        public string[] AttributeValues = new string[8];

        /// <summary>A comment's data; a doctype's name, null when missing.</summary>
        public string Data;

        /// <summary>A doctype's identifiers, null when missing, and its force-quirks flag.</summary>
        public string PublicId, SystemId;
        public bool ForceQuirks;

        /// <summary>A character token's characters: <see cref="TextLength"/> of <see cref="TextBuffer"/> from <see cref="TextStart"/>.</summary>
        public char[] TextBuffer = new char[256];
        public int TextStart, TextLength;

        public ReadOnlySpan<char> Text => new ReadOnlySpan<char>(TextBuffer, TextStart, TextLength);

        /// <summary>The value of attribute <paramref name="name"/>, or null.</summary>
        public string GetAttribute(int name)
        {
            int index = Array.IndexOf(AttributeNames, name, 0, AttributeCount);
            return index >= 0 ? AttributeValues[index] : null;
        }

        public void AddAttribute(int name, string value)
        {
            if (AttributeCount == AttributeNames.Length)
            {
                Array.Resize(ref AttributeNames, AttributeCount * 2);
                Array.Resize(ref AttributeValues, AttributeCount * 2);
            }
            AttributeNames[AttributeCount] = name;
            AttributeValues[AttributeCount++] = value;
        }

        /// <summary>Lets go of the text and values the last token held, once the document is parsed.</summary>
        public void Release()
        {
            (TextBuffer, TextStart, TextLength) = ([], 0, 0);
            Array.Clear(AttributeValues);
            (AttributeCount, Data, PublicId, SystemId) = (0, null, null, null);
        }

        /// <summary>Makes this a start or end tag named <paramref name="name"/> with no attributes, as the tree builder's own tokens are.</summary>
        public HtmlToken AsTag(HtmlTokenKind kind, int name)
        {
            Kind = kind;
            Name = name;
            SelfClosing = false;
            AttributeCount = 0;
            return this;
        }
    }
}
