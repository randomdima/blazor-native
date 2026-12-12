using System;
using BlazorNative.Parsing;

namespace BlazorNative.Html
{
    /// <summary>Character references (WHATWG HTML §13.2.5.77–84), named from the engine's table of HTML's references.</summary>
    internal sealed partial class HtmlTokenizer
    {
        /// <summary>The longest reference name (<c>CounterClockwiseContourIntegral</c>) and one more.</summary>
        private const int LongestReference = 32;

        private readonly char[] _reference = new char[LongestReference];

        /// <summary>The reference after a consumed <c>&amp;</c>, decoded into the text or, <paramref name="inAttribute"/>, the attribute's value.</summary>
        private void AppendCharacterReference(bool inAttribute)
        {
            int c = Read();
            Unread();
            string decoded = c == '#' ? NumericReference() : IsAsciiAlpha(c) || char.IsAsciiDigit((char)Math.Max(c, 0)) ? NamedReference(inAttribute) : "&";
            if (inAttribute)
                _value.Append(decoded);
            else
                AppendText(decoded);
        }

        private string NamedReference(bool inAttribute)
        {
            int start = _position;
            int length = 0;
            int c;
            while (length < LongestReference && (c = Read()) != Eof && char.IsAsciiLetterOrDigit((char)c))
                _reference[length++] = (char)c;
            _position = start + length;
            ReadOnlySpan<char> name = _reference.AsSpan(0, length);
            if (length < LongestReference && Read() == ';' && Entities.Find(name) is { } whole)
                return whole;
            int matched = Entities.FindLegacyPrefix(name, out string legacy);
            if (matched == 0)
            {
                _position = start;
                return "&";
            }
            _position = start + matched;
            if (inAttribute)
            {
                int next = Read();
                Unread();
                if (next == '=' || IsAsciiAlpha(next) || next is >= '0' and <= '9')
                {
                    _position = start;
                    return "&";
                }
            }
            Error();
            return legacy;
        }

        private string NumericReference()
        {
            _position++;                                                    // the '#'
            int c = Read();
            bool hex = c is 'x' or 'X';
            if (!hex)
                Unread();
            int digitsStart = _position;
            long value = 0;
            while (true)
            {
                c = Read();
                int digit = c is >= '0' and <= '9' ? c - '0' : hex && c is >= 'a' and <= 'f' ? c - 'a' + 10 : hex && c is >= 'A' and <= 'F' ? c - 'A' + 10 : -1;
                if (digit < 0)
                    break;
                value = Math.Min(value * (hex ? 16 : 10) + digit, 0x110000);
            }
            if (_position - 1 == digitsStart)
            {
                Error();
                _position = digitsStart;
                return hex ? "&#" + (char)_chars[digitsStart - 1] : "&#";
            }
            if (c != ';')
            {
                Error();
                Unread();
            }
            return Character((int)value);
        }

        /// <summary>§13.2.5.84: the character a number names, the C1 controls read as windows-1252, invalid ones replaced.</summary>
        private string Character(int value)
        {
            if (value == 0 || value > 0x10FFFF || value is >= 0xD800 and <= 0xDFFF)
            {
                Error();
                return "�";
            }
            if (value is >= 0x80 and <= 0x9F)
            {
                Error();
                char replacement = C1Replacements[value - 0x80];
                if (replacement != '\0')
                    return replacement.ToString();
            }
            else if (value is (>= 0xFDD0 and <= 0xFDEF) || (value & 0xFFFE) == 0xFFFE || value == 0x0D || (value < 0x20 && !IsWhitespace(value)) || value == 0x7F)
                Error();
            return value < 0x10000 ? ((char)value).ToString() : char.ConvertFromUtf32(value);
        }

        /// <summary>What a reference to U+0080–U+009F stands for, as windows-1252 has it; U+0000 where it is the control itself.</summary>
        private static readonly char[] C1Replacements =
        [
            '€', '\0', '‚', 'ƒ', '„', '…', '†', '‡', 'ˆ', '‰', 'Š', '‹', 'Œ', '\0', 'Ž', '\0',
            '\0', '‘', '’', '“', '”', '•', '–', '—', '˜', '™', 'š', '›', 'œ', '\0', 'ž', 'Ÿ',
        ];
    }
}
