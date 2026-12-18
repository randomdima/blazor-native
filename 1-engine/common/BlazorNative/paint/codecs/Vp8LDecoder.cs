using System;
using System.IO;

namespace BlazorNative.Images
{
    /// <summary>
    /// WebP's lossless bitstream (RFC 9649 §3): the four transforms, prefix codes with meta prefix codes, LZ77 backward
    /// references and the colour cache. Pixels are ARGB words (alpha in the top byte), as the format defines them.
    /// </summary>
    internal sealed class Vp8LDecoder
    {
        private readonly byte[] _data;
        private int _at;
        private readonly int _end;
        private ulong _bits;
        private int _bitCount;

        private Vp8LDecoder(byte[] data, int start, int end) => (_data, _at, _end) = (data, start, end);

        /// <summary>A VP8L chunk's image: its size from the header after the 0x2F signature, then the image stream.</summary>
        /// <exception cref="InvalidDataException">Not a lossless bitstream this decoder reads.</exception>
        public static (int Width, int Height, uint[] Argb) Decode(byte[] data, int start, int end)
        {
            if (end - start < 5 || data[start] != 0x2F)
                throw new InvalidDataException("not a WebP lossless bitstream");
            var decoder = new Vp8LDecoder(data, start + 1, end);
            int width = decoder.Bits(14) + 1, height = decoder.Bits(14) + 1;
            decoder.Bits(1); // alpha_is_used: a hint only
            if (decoder.Bits(3) != 0)
                throw new InvalidDataException("a WebP lossless bitstream of an unknown version");
            if ((long)width * height > 1 << 26)
                throw new InvalidDataException($"a WebP lossless image of {width}x{height}");
            return (width, height, decoder.ImageStream(width, height));
        }

        /// <summary>An image stream of a known size (an ALPH chunk's: §2.7.1.2), its transforms included.</summary>
        public static uint[] DecodeStream(byte[] data, int start, int end, int width, int height) => new Vp8LDecoder(data, start, end).ImageStream(width, height);

        /// <summary>The size of a VP8L bitstream's image, without decoding it.</summary>
        public static (int Width, int Height) Size(ReadOnlySpan<byte> data)
        {
            if (data.Length < 5 || data[0] != 0x2F)
                throw new InvalidDataException("not a WebP lossless bitstream");
            uint header = (uint)(data[1] | data[2] << 8 | data[3] << 16 | data[4] << 24);
            return ((int)(header & 0x3FFF) + 1, (int)(header >> 14 & 0x3FFF) + 1);
        }

        private void Fill()
        {
            while (_bitCount <= 56)
            {
                // Past the end: zeros, the bitstream's fault, caught where it matters by the image running out of codes.
                ulong b = _at < _end ? _data[_at] : 0UL;
                _at++;
                _bits |= b << _bitCount;
                _bitCount += 8;
            }
        }

        private int Bits(int count)
        {
            if (count == 0)
                return 0;
            if (_bitCount < count)
                Fill();
            int value = (int)(_bits & ((1UL << count) - 1));
            _bits >>= count;
            _bitCount -= count;
            return value;
        }

        /// <summary>Whether a bit past the data has been read: libwebp then fails the image, and so does this decoder.</summary>
        private bool Overrun => (long)_at * 8 - _bitCount > (long)_end * 8;

        private enum Transform { Predictor, Colour, SubtractGreen, ColourIndexing }

        /// <summary>§3.5, §3.8: the transforms, then the spatially coded image; the transforms undone last read first.</summary>
        private uint[] ImageStream(int width, int height)
        {
            var transforms = new (Transform Type, int Bits, int Width, uint[] Data)[4];
            int count = 0, codedWidth = width;
            bool[] seen = new bool[4];
            while (Bits(1) == 1)
            {
                var type = (Transform)Bits(2);
                if (seen[(int)type])
                    throw new InvalidDataException("a WebP lossless transform used twice");
                seen[(int)type] = true;
                switch (type)
                {
                    case Transform.Predictor or Transform.Colour:
                    {
                        int bits = Bits(3) + 2;
                        uint[] blocks = EntropyCodedImage(Divide(codedWidth, bits), Divide(height, bits));
                        transforms[count++] = (type, bits, codedWidth, blocks);
                        break;
                    }
                    case Transform.SubtractGreen:
                        transforms[count++] = (type, 0, codedWidth, null);
                        break;
                    default:
                    {
                        int size = Bits(8) + 1;
                        uint[] table = EntropyCodedImage(size, 1);
                        for (int i = 1; i < size; i++)
                            table[i] = AddPixels(table[i], table[i - 1]);
                        int bits = size > 16 ? 0 : size > 4 ? 1 : size > 2 ? 2 : 3;
                        transforms[count++] = (type, bits, codedWidth, table);
                        codedWidth = Divide(codedWidth, bits);
                        break;
                    }
                }
            }
            uint[] pixels = SpatiallyCodedImage(codedWidth, height, true);
            int visible = _rowsDecoded < 0 ? height : _rowsDecoded / 16 * 16;
            for (int t = count - 1; t >= 0; t--)
            {
                (Transform type, int bits, int w, uint[] data) = transforms[t];
                switch (type)
                {
                    case Transform.Predictor:
                        InversePredictor(pixels, w, height, bits, data);
                        break;
                    case Transform.Colour:
                        InverseColour(pixels, w, height, bits, data);
                        break;
                    case Transform.SubtractGreen:
                        for (int i = 0; i < w * height; i++)
                        {
                            uint argb = pixels[i];
                            uint green = argb >> 8 & 0xFF;
                            pixels[i] = (argb & 0xFF00FF00) | ((argb & 0x00FF00FF) + (green << 16 | green) & 0x00FF00FF);
                        }
                        break;
                    default:
                        pixels = InverseIndexing(pixels, w, height, bits, data);
                        break;
                }
            }
            pixels.AsSpan(visible * width).Clear();
            return pixels;
        }

        private static int Divide(int size, int bits) => (size + (1 << bits) - 1) >> bits;

        private static uint AddPixels(uint a, uint b) =>
            ((a & 0xFF00FF00) + (b & 0xFF00FF00) & 0xFF00FF00) | ((a & 0x00FF00FF) + (b & 0x00FF00FF) & 0x00FF00FF);

        /// <summary>A subresolution image or the colour table: a colour cache but no meta prefix codes (§3.8.3).</summary>
        private uint[] EntropyCodedImage(int width, int height) => SpatiallyCodedImage(width, height, false);

        private const int Literals = 256, LengthCodes = 24, DistanceCodes = 40;

        private uint[] SpatiallyCodedImage(int width, int height, bool main)
        {
            int cacheBits = 0;
            if (Bits(1) == 1)
            {
                cacheBits = Bits(4);
                if (cacheBits is < 1 or > 11)
                    throw new InvalidDataException("a WebP lossless colour cache out of range");
            }
            int prefixBits = 0, prefixWidth = 0;
            uint[] entropy = null;
            int groups = 1;
            if (main && Bits(1) == 1)
            {
                prefixBits = Bits(3) + 2;
                prefixWidth = Divide(width, prefixBits);
                entropy = EntropyCodedImage(prefixWidth, Divide(height, prefixBits));
                for (int i = 0; i < entropy.Length; i++)
                {
                    entropy[i] = entropy[i] >> 8 & 0xFFFF;
                    groups = Math.Max(groups, (int)entropy[i] + 1);
                }
            }
            int cacheSize = cacheBits > 0 ? 1 << cacheBits : 0;
            var codes = new PrefixCode[groups * 5];
            for (int g = 0; g < groups; g++)
            {
                codes[g * 5] = ReadCode(Literals + LengthCodes + cacheSize);
                codes[g * 5 + 1] = ReadCode(Literals);
                codes[g * 5 + 2] = ReadCode(Literals);
                codes[g * 5 + 3] = ReadCode(Literals);
                codes[g * 5 + 4] = ReadCode(DistanceCodes);
            }
            return EntropyCodedPixels(width, height, codes, entropy, prefixBits, prefixWidth, cacheBits, main);
        }

        /// <summary>The main image's rows decoded before its data ended; −1 when it held them all.</summary>
        private int _rowsDecoded = -1;

        /// <summary>§3.7.2.3: the pixels, each a literal, a backward reference or a colour cache entry, with its block's prefix code group.</summary>
        /// <remarks>
        /// When the main image's data ends early, the pixels read past it are dropped and decoding stops: libwebp's incremental
        /// decoder, which Chromium uses, then shows the rows decoded in whole groups of 16 (<see cref="ImageStream"/>). Any
        /// other image ending early fails.
        /// </remarks>
        private uint[] EntropyCodedPixels(int width, int height, PrefixCode[] codes, uint[] entropy, int prefixBits, int prefixWidth, int cacheBits, bool main)
        {
            int total = width * height;
            var pixels = new uint[total];
            uint[] cache = cacheBits > 0 ? new uint[1 << cacheBits] : null;
            int cacheShift = 32 - cacheBits;
            int cached = 0;
            int group = 0;
            int mask = entropy == null ? -1 : (1 << prefixBits) - 1;
            int previous = 0;
            for (int i = 0; i < total;)
            {
                if (Overrun)
                    return Ended(previous, width, main, pixels);
                previous = i;
                int x = i % width, y = i / width;
                if (entropy != null && (x & mask) == 0)
                    group = (int)entropy[(y >> prefixBits) * prefixWidth + (x >> prefixBits)] * 5;
                int symbol = codes[group].Read(this);
                if (symbol < Literals)
                {
                    int red = codes[group + 1].Read(this), blue = codes[group + 2].Read(this), alpha = codes[group + 3].Read(this);
                    pixels[i++] = (uint)(alpha << 24 | red << 16 | symbol << 8 | blue);
                }
                else if (symbol < Literals + LengthCodes)
                {
                    int length = PrefixValue(symbol - Literals);
                    int distanceCode = PrefixValue(codes[group + 4].Read(this));
                    int distance = DistanceFromCode(distanceCode, width);
                    if (distance > i || i + length > total)
                        throw new InvalidDataException("a WebP lossless backward reference out of the image");
                    for (int k = 0; k < length; k++, i++)
                        pixels[i] = pixels[i - distance];
                    // The group changes at block boundaries crossed by the copy: picked up at the next symbol's block.
                    if (entropy != null)
                    {
                        int nx = i % width, ny = i / width;
                        if (i < total)
                            group = (int)entropy[(ny >> prefixBits) * prefixWidth + (nx >> prefixBits)] * 5;
                    }
                }
                else
                {
                    if (cache == null)
                        throw new InvalidDataException("a WebP lossless colour cache code without a cache");
                    // Bring the cache up to date with the pixels before this one, then read from it.
                    for (; cached < i; cached++)
                        cache[(0x1E35A7BD * pixels[cached]) >> cacheShift] = pixels[cached];
                    pixels[i++] = cache[symbol - Literals - LengthCodes];
                }
                if (cache != null)
                {
                    for (; cached < i; cached++)
                        cache[(0x1E35A7BD * pixels[cached]) >> cacheShift] = pixels[cached];
                }
            }
            return Overrun ? Ended(previous, width, main, pixels) : pixels;
        }

        /// <summary>The pixels before <paramref name="valid"/> of a main image whose data ended; an exception for any other image.</summary>
        private uint[] Ended(int valid, int width, bool main, uint[] pixels)
        {
            if (!main)
                throw new InvalidDataException("a WebP lossless image's data ends early");
            _rowsDecoded = valid / width;
            return pixels;
        }

        /// <summary>§3.6.2.2: a length or distance from its prefix code and extra bits.</summary>
        private int PrefixValue(int code)
        {
            if (code < 4)
                return code + 1;
            int extra = (code - 2) >> 1;
            int offset = (2 + (code & 1)) << extra;
            return offset + Bits(extra) + 1;
        }

        /// <summary>§3.6.2.2.1: distance codes 1–120 name a neighbour by (dx, dy), packed here as dy · 16 + 8 − dx.</summary>
        private static ReadOnlySpan<byte> DistanceMap =>
        [
            0x18, 0x07, 0x17, 0x19, 0x28, 0x06, 0x27, 0x29, 0x16, 0x1A, 0x26, 0x2A, 0x38, 0x05, 0x37, 0x39, 0x15, 0x1B, 0x36, 0x3A,
            0x25, 0x2B, 0x48, 0x04, 0x47, 0x49, 0x14, 0x1C, 0x35, 0x3B, 0x46, 0x4A, 0x24, 0x2C, 0x58, 0x45, 0x4B, 0x34, 0x3C, 0x03,
            0x57, 0x59, 0x13, 0x1D, 0x56, 0x5A, 0x23, 0x2D, 0x44, 0x4C, 0x55, 0x5B, 0x33, 0x3D, 0x68, 0x02, 0x67, 0x69, 0x12, 0x1E,
            0x66, 0x6A, 0x22, 0x2E, 0x54, 0x5C, 0x43, 0x4D, 0x65, 0x6B, 0x32, 0x3E, 0x78, 0x01, 0x77, 0x79, 0x53, 0x5D, 0x11, 0x1F,
            0x64, 0x6C, 0x42, 0x4E, 0x76, 0x7A, 0x21, 0x2F, 0x75, 0x7B, 0x31, 0x3F, 0x63, 0x6D, 0x52, 0x5E, 0x00, 0x74, 0x7C, 0x41,
            0x4F, 0x10, 0x20, 0x62, 0x6E, 0x30, 0x73, 0x7D, 0x51, 0x5F, 0x40, 0x72, 0x7E, 0x61, 0x6F, 0x50, 0x71, 0x7F, 0x60, 0x70,
        ];

        private static int DistanceFromCode(int code, int width)
        {
            if (code > 120)
                return code - 120;
            int packed = DistanceMap[code - 1];
            int dy = packed >> 4, dx = 8 - (packed & 15);
            return Math.Max(1, dx + dy * width);
        }

        /// <summary>A canonical prefix code (§3.7.2.1), read LSB first: an 8-bit root table, longer codes through second-level tables.</summary>
        private sealed class PrefixCode
        {
            private const int RootBits = 8;
            // An entry: the symbol (or the second-level table's offset) in the low 16 bits, the bits to consume above them;
            // Link marks a root entry that points to a second-level table of (entry's bits) index bits.
            private const int Link = 1 << 30;
            private readonly int[] _table;
            private readonly int _single = -1;

            public PrefixCode(int symbol) => _single = symbol;

            public PrefixCode(ReadOnlySpan<byte> lengths)
            {
                Span<int> counts = stackalloc int[16];
                int symbols = 0, last = 0;
                for (int s = 0; s < lengths.Length; s++)
                {
                    if (lengths[s] > 0)
                    {
                        counts[lengths[s]]++;
                        symbols++;
                        last = s;
                    }
                }
                if (symbols == 0)
                    throw new InvalidDataException("a WebP lossless prefix code without symbols");
                if (symbols == 1)
                {
                    _single = last;
                    return;
                }
                // The code must be complete (Kraft's sum exactly 1), as libwebp requires.
                int left = 1, maxLength = 0;
                for (int length = 1; length < 16; length++)
                {
                    left = (left << 1) - counts[length];
                    if (left < 0)
                        throw new InvalidDataException("a WebP lossless prefix code with too many codes");
                    if (counts[length] > 0)
                        maxLength = length;
                }
                if (left != 0)
                    throw new InvalidDataException("an incomplete WebP lossless prefix code");
                // Canonical codes (§3.7.2.1, as Deflate's): the first code of each length, then the symbols in order; stored
                // bit-reversed, as the stream is read least significant bit first.
                Span<int> next = stackalloc int[16];
                for (int length = 1, code = 0; length < 16; length++)
                {
                    next[length] = code;
                    code = (code + counts[length]) << 1;
                }
                var reversedCodes = new int[lengths.Length];
                int subBits = Math.Max(0, maxLength - RootBits), subtables = 0;
                Span<bool> rootUsed = stackalloc bool[1 << RootBits];
                for (int s = 0; s < lengths.Length; s++)
                {
                    int length = lengths[s];
                    if (length == 0)
                        continue;
                    reversedCodes[s] = Reverse(next[length]++, length);
                    if (length > RootBits && !rootUsed[reversedCodes[s] & ((1 << RootBits) - 1)])
                    {
                        rootUsed[reversedCodes[s] & ((1 << RootBits) - 1)] = true;
                        subtables++;
                    }
                }
                var table = new int[(1 << RootBits) + (subtables << subBits)];
                int used = 1 << RootBits;
                Span<int> subtableOf = stackalloc int[1 << RootBits];
                subtableOf.Fill(-1);
                for (int s = 0; s < lengths.Length; s++)
                {
                    int length = lengths[s];
                    if (length == 0)
                        continue;
                    int reversed = reversedCodes[s];
                    if (length <= RootBits)
                    {
                        for (int i = reversed; i < 1 << RootBits; i += 1 << length)
                            table[i] = length << 16 | s;
                        continue;
                    }
                    int root = reversed & ((1 << RootBits) - 1);
                    if (subtableOf[root] < 0)
                    {
                        subtableOf[root] = used;
                        table[root] = Link | subBits << 16 | used;
                        used += 1 << subBits;
                    }
                    int high = reversed >> RootBits, step = 1 << (length - RootBits);
                    for (int i = high; i < 1 << subBits; i += step)
                        table[subtableOf[root] + i] = (length - RootBits) << 16 | s;
                }
                _table = table;
            }

            private static int Reverse(int code, int length)
            {
                int reversed = 0;
                for (int i = 0; i < length; i++, code >>= 1)
                    reversed = reversed << 1 | (code & 1);
                return reversed;
            }

            public int Read(Vp8LDecoder reader)
            {
                if (_single >= 0)
                    return _single;
                if (reader._bitCount < 15)
                    reader.Fill();
                ulong bits = reader._bits;
                int entry = _table[(int)(bits & ((1 << RootBits) - 1))];
                if ((entry & Link) != 0)
                {
                    int subBits = entry >> 16 & 0xFF;
                    entry = _table[(entry & 0xFFFF) + (int)(bits >> RootBits & ((1UL << subBits) - 1))];
                    reader._bits >>= RootBits;
                    reader._bitCount -= RootBits;
                }
                int length = entry >> 16;
                reader._bits >>= length;
                reader._bitCount -= length;
                return entry & 0xFFFF;
            }
        }

        private static ReadOnlySpan<byte> CodeLengthOrder => [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

        /// <summary>§3.7.2.1: a prefix code's lengths, simple (one or two symbols) or normal (themselves prefix coded).</summary>
        private PrefixCode ReadCode(int alphabet)
        {
            var lengths = new byte[alphabet];
            if (Bits(1) == 1)
            {
                int symbols = Bits(1) + 1;
                int first = Bits(Bits(1) == 1 ? 8 : 1);
                if (first >= alphabet)
                    throw new InvalidDataException("a WebP lossless simple code's symbol out of its alphabet");
                if (symbols == 1)
                    return new PrefixCode(first);
                int second = Bits(8);
                if (first >= alphabet || second >= alphabet)
                    throw new InvalidDataException("a WebP lossless simple code's symbol out of its alphabet");
                (lengths[first], lengths[second]) = (1, 1);
                return new PrefixCode(lengths);
            }
            Span<byte> codeLengthLengths = stackalloc byte[19];
            int count = Bits(4) + 4;
            for (int i = 0; i < count; i++)
                codeLengthLengths[CodeLengthOrder[i]] = (byte)Bits(3);
            var lengthCode = new PrefixCode(codeLengthLengths);
            // libwebp's reading: max_symbol counts the code-length symbols read, repeats included.
            int maxSymbol = alphabet;
            if (Bits(1) == 1)
            {
                int bits = 2 + 2 * Bits(3);
                maxSymbol = 2 + Bits(bits);
                if (maxSymbol > alphabet)
                    throw new InvalidDataException("a WebP lossless code's max_symbol past its alphabet");
            }
            int previous = 8;
            for (int s = 0; s < alphabet;)
            {
                if (maxSymbol-- == 0)
                    break;
                int code = lengthCode.Read(this);
                if (code < 16)
                {
                    lengths[s++] = (byte)code;
                    if (code != 0)
                        previous = code;
                    continue;
                }
                int repeat = code switch { 16 => 3 + Bits(2), 17 => 3 + Bits(3), _ => 11 + Bits(7) };
                if (s + repeat > alphabet)
                    throw new InvalidDataException("a WebP lossless code length repeat past its alphabet");
                lengths.AsSpan(s, repeat).Fill(code == 16 ? (byte)previous : (byte)0);
                s += repeat;
            }
            return new PrefixCode(lengths);
        }

        /// <summary>§3.5.1: each pixel plus its block's predictor of the pixels decoded before it.</summary>
        private static void InversePredictor(uint[] pixels, int width, int height, int bits, uint[] modes)
        {
            int blocksPerRow = Divide(width, bits);
            pixels[0] = AddPixels(pixels[0], 0xFF000000);
            for (int x = 1; x < width; x++)
                pixels[x] = AddPixels(pixels[x], pixels[x - 1]);
            for (int y = 1; y < height; y++)
            {
                int row = y * width;
                pixels[row] = AddPixels(pixels[row], pixels[row - width]);
                for (int x = 1; x < width; x++)
                {
                    int i = row + x;
                    int mode = (int)(modes[(y >> bits) * blocksPerRow + (x >> bits)] >> 8 & 0xFF);
                    uint left = pixels[i - 1], top = pixels[i - width], topLeft = pixels[i - width - 1], topRight = pixels[i - width + 1];
                    uint predicted = mode switch
                    {
                        0 => 0xFF000000,
                        1 => left,
                        2 => top,
                        3 => topRight,
                        4 => topLeft,
                        5 => Average2(Average2(left, topRight), top),
                        6 => Average2(left, topLeft),
                        7 => Average2(left, top),
                        8 => Average2(topLeft, top),
                        9 => Average2(top, topRight),
                        10 => Average2(Average2(left, topLeft), Average2(top, topRight)),
                        11 => Select(left, top, topLeft),
                        12 => ClampAddSubtractFull(left, top, topLeft),
                        13 => ClampAddSubtractHalf(Average2(left, top), topLeft),
                        _ => 0xFF000000, // 14 and 15 are not defined; libwebp predicts black as mode 0 does.
                    };
                    pixels[i] = AddPixels(pixels[i], predicted);
                }
            }
        }

        private static uint Average2(uint a, uint b) => (((a ^ b) & 0xFEFEFEFE) >> 1) + (a & b);

        private static int Channel(uint argb, int shift) => (int)(argb >> shift & 0xFF);

        private static uint Select(uint left, uint top, uint topLeft)
        {
            int distanceToLeft = 0, distanceToTop = 0;
            for (int shift = 0; shift < 32; shift += 8)
            {
                int estimate = Channel(left, shift) + Channel(top, shift) - Channel(topLeft, shift);
                distanceToLeft += Math.Abs(estimate - Channel(left, shift));
                distanceToTop += Math.Abs(estimate - Channel(top, shift));
            }
            return distanceToLeft < distanceToTop ? left : top;
        }

        private static uint ClampAddSubtractFull(uint a, uint b, uint c)
        {
            uint result = 0;
            for (int shift = 0; shift < 32; shift += 8)
                result |= (uint)Math.Clamp(Channel(a, shift) + Channel(b, shift) - Channel(c, shift), 0, 255) << shift;
            return result;
        }

        private static uint ClampAddSubtractHalf(uint a, uint b)
        {
            uint result = 0;
            for (int shift = 0; shift < 32; shift += 8)
            {
                int x = Channel(a, shift);
                result |= (uint)Math.Clamp(x + (x - Channel(b, shift)) / 2, 0, 255) << shift;
            }
            return result;
        }

        /// <summary>§3.5.2: red and blue plus the deltas of their block's colour transform element.</summary>
        private static void InverseColour(uint[] pixels, int width, int height, int bits, uint[] elements)
        {
            int blocksPerRow = Divide(width, bits);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    uint element = elements[(y >> bits) * blocksPerRow + (x >> bits)];
                    sbyte greenToRed = (sbyte)element, greenToBlue = (sbyte)(element >> 8), redToBlue = (sbyte)(element >> 16);
                    int i = y * width + x;
                    uint argb = pixels[i];
                    sbyte green = (sbyte)(argb >> 8);
                    int red = (int)(argb >> 16 & 0xFF) + ((greenToRed * green) >> 5);
                    int blue = (int)(argb & 0xFF) + ((greenToBlue * green) >> 5);
                    blue += (redToBlue * (sbyte)red) >> 5;
                    pixels[i] = (argb & 0xFF00FF00) | (uint)(red & 0xFF) << 16 | (uint)(blue & 0xFF);
                }
            }
        }

        /// <summary>§3.5.4: the colour table's entries for the indices in green, unbundled from 2, 4 or 8 a pixel.</summary>
        private static uint[] InverseIndexing(uint[] packed, int width, int height, int bits, uint[] table)
        {
            var pixels = new uint[width * height];
            int packedWidth = Divide(width, bits);
            int perPixel = 1 << bits, indexBits = 8 >> bits, indexMask = (1 << indexBits) - 1;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int green = (int)(packed[y * packedWidth + (x >> bits)] >> 8 & 0xFF);
                    int index = green >> ((x & (perPixel - 1)) * indexBits) & indexMask;
                    pixels[y * width + x] = index < table.Length ? table[index] : 0;
                }
            }
            return pixels;
        }
    }
}
