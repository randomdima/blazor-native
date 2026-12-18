using System;
using System.Buffers.Binary;
using System.IO;

namespace BlazorNative.Images
{
    /// <summary>
    /// GIF (87a and 89a): the first frame on the logical screen, its colour table (local or global), its transparent index
    /// from a graphic control extension, interlacing. The rest of the screen is transparent, as Chromium draws a GIF's first
    /// frame; later frames are not read.
    /// </summary>
    public static class GifDecoder
    {
        public static bool Recognises(ReadOnlySpan<byte> data) => data.Length >= 6 && (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8));

        /// <exception cref="InvalidDataException">Not a GIF this decoder reads.</exception>
        public static DecodedImage Decode(byte[] data)
        {
            if (!Recognises(data) || data.Length < 13)
                throw new InvalidDataException("not a GIF");
            int width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(6)), height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8));
            int flags = data[10];
            int at = 13;
            ReadOnlySpan<byte> global = default;
            if ((flags & 0x80) != 0)
            {
                int size = 3 << ((flags & 7) + 1);
                if (at + size > data.Length)
                    throw new InvalidDataException("a GIF's global colour table runs past the end");
                global = data.AsSpan(at, size);
                at += size;
            }
            int transparent = -1;
            while (at < data.Length)
            {
                switch (data[at++])
                {
                    case 0x21:
                    {
                        if (at >= data.Length)
                            throw new InvalidDataException("a GIF extension past the end");
                        int label = data[at++];
                        // Graphic control: block size 4, then flags (bit 0: a transparent index), delay, the index.
                        if (label == 0xF9 && at + 5 <= data.Length && data[at] >= 4)
                            transparent = (data[at + 1] & 1) != 0 ? data[at + 4] : -1;
                        at = SkipSubBlocks(data, at);
                        break;
                    }
                    case 0x2C:
                        return Frame(data, at, width, height, global, transparent);
                    case 0x3B:
                        throw new InvalidDataException("a GIF without an image");
                    default:
                        throw new InvalidDataException($"a GIF block 0x{data[at - 1]:X2}");
                }
            }
            throw new InvalidDataException("a GIF without an image");
        }

        private static int SkipSubBlocks(byte[] data, int at)
        {
            while (at < data.Length && data[at] != 0)
                at += data[at] + 1;
            return at + 1;
        }

        private static DecodedImage Frame(byte[] data, int at, int screenWidth, int screenHeight, ReadOnlySpan<byte> global, int transparent)
        {
            if (at + 9 > data.Length)
                throw new InvalidDataException("a GIF image descriptor past the end");
            int left = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at)), top = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at + 2));
            int width = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at + 4)), height = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at + 6));
            int flags = data[at + 8];
            at += 9;
            ReadOnlySpan<byte> palette = global;
            if ((flags & 0x80) != 0)
            {
                int size = 3 << ((flags & 7) + 1);
                if (at + size > data.Length)
                    throw new InvalidDataException("a GIF's local colour table runs past the end");
                palette = data.AsSpan(at, size);
                at += size;
            }
            if (palette.IsEmpty)
                throw new InvalidDataException("a GIF image without a colour table");
            // A screen smaller than its first frame grows to it, as browsers size such a GIF.
            screenWidth = Math.Max(screenWidth, left + width);
            screenHeight = Math.Max(screenHeight, top + height);
            if (screenWidth == 0 || screenHeight == 0 || (long)screenWidth * screenHeight > 1 << 26)
                throw new InvalidDataException($"a GIF of {screenWidth}x{screenHeight}");
            if (at >= data.Length)
                throw new InvalidDataException("a GIF image without data");
            int minimumCodeSize = data[at++];
            if (minimumCodeSize is < 1 or > 11)
                throw new InvalidDataException($"a GIF of LZW code size {minimumCodeSize}");
            var indices = new byte[width * height];
            int decoded = Lzw(data, at, minimumCodeSize, indices);
            var rgba = new byte[screenWidth * screenHeight * 4];
            bool interlaced = (flags & 0x40) != 0;
            int colours = palette.Length / 3;
            for (int n = 0; n < decoded; n++)
            {
                int row = n / width, x = n % width;
                int y = interlaced ? InterlacedRow(row, height) : row;
                int index = indices[n];
                // An index past the table, like the transparent one, leaves its pixel transparent.
                if (index == transparent || index >= colours)
                    continue;
                int target = ((top + y) * screenWidth + left + x) * 4;
                (rgba[target], rgba[target + 1], rgba[target + 2], rgba[target + 3]) = (palette[index * 3], palette[index * 3 + 1], palette[index * 3 + 2], 255);
            }
            return new DecodedImage(screenWidth, screenHeight, rgba);
        }

        /// <summary>The image row of the <paramref name="n"/>th row stored: rows 0, 8, 16 …, then 4, 12 …, then 2, 6 …, then 1, 3 ….</summary>
        private static int InterlacedRow(int n, int height)
        {
            int pass1 = (height + 7) / 8, pass2 = (height + 3) / 8, pass3 = (height + 1) / 4;
            if (n < pass1)
                return n * 8;
            n -= pass1;
            if (n < pass2)
                return 4 + n * 8;
            n -= pass2;
            if (n < pass3)
                return 2 + n * 4;
            return 1 + (n - pass3) * 2;
        }

        /// <summary>
        /// The LZW-coded indices of the image's data sub-blocks at <paramref name="at"/>, codes read least significant bit
        /// first, growing to 12 bits; the table full, codes stay at 12 bits until a clear. How many indices were decoded:
        /// fewer than the image's when the data ends early (the rest of the frame stays transparent, as Chromium shows it).
        /// </summary>
        private static int Lzw(byte[] data, int at, int minimumCodeSize, byte[] output)
        {
            const int MaxCodes = 4096;
            var prefix = new short[MaxCodes];
            var suffix = new byte[MaxCodes];
            var lengths = new short[MaxCodes];
            int clear = 1 << minimumCodeSize, end = clear + 1;
            int codeSize = minimumCodeSize + 1, next = clear + 2, previous = -1;
            for (int i = 0; i < clear; i++)
                (suffix[i], lengths[i]) = ((byte)i, 1);
            int count = 0, blockLeft = 0;
            uint bits = 0;
            int bitCount = 0;
            while (count < output.Length)
            {
                while (bitCount < codeSize)
                {
                    if (blockLeft == 0)
                    {
                        if (at >= data.Length || data[at] == 0)
                            return count;
                        blockLeft = data[at++];
                    }
                    if (at >= data.Length)
                        return count;
                    bits |= (uint)data[at++] << bitCount;
                    bitCount += 8;
                    blockLeft--;
                }
                int code = (int)(bits & ((1u << codeSize) - 1));
                bits >>= codeSize;
                bitCount -= codeSize;
                if (code == clear)
                {
                    (codeSize, next, previous) = (minimumCodeSize + 1, clear + 2, -1);
                    continue;
                }
                if (code == end)
                    return count;
                int first;
                if (code < next)
                    first = Emit(code, prefix, suffix, lengths, output, ref count);
                else if (code == next && previous >= 0)
                {
                    // The code being defined: the previous string and its own first index.
                    first = Emit(previous, prefix, suffix, lengths, output, ref count);
                    if (count < output.Length)
                        output[count++] = (byte)first;
                }
                else
                    return count; // a code not yet defined: corrupt data, decoded so far kept
                if (previous >= 0 && next < MaxCodes)
                {
                    (prefix[next], suffix[next], lengths[next]) = ((short)previous, (byte)first, (short)(lengths[previous] + 1));
                    next++;
                    if (next == 1 << codeSize && codeSize < 12)
                        codeSize++;
                }
                previous = code;
            }
            return count;
        }

        /// <summary>The string of <paramref name="code"/> written at <paramref name="count"/> (cut at the output's end); its first index.</summary>
        private static int Emit(int code, short[] prefix, byte[] suffix, short[] lengths, byte[] output, ref int count)
        {
            int length = lengths[code];
            int end = count + length;
            for (int c = code, i = end - 1; i >= count; i--, c = prefix[c])
            {
                if (i < output.Length)
                    output[i] = suffix[c];
                if (i == count)
                {
                    int first = suffix[c];
                    count = Math.Min(end, output.Length);
                    return first;
                }
            }
            return 0;
        }
    }
}
