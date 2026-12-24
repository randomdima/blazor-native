using System;
using System.Buffers.Binary;

namespace BlazorNative.Images
{
    /// <summary>An encoded raster image's size from its headers, without its pixels (Memory-Plan.md ME15).</summary>
    internal static class ImageHeader
    {
        private const long MaxPixels = 1 << 26;             // the decoders' own bound

        /// <summary>
        /// The size <see cref="ImageStore.Decode"/> gives <paramref name="data"/>; false for an SVG, and for whatever the
        /// headers leave in doubt, which decoding then reads or refuses.
        /// </summary>
        public static bool TryRead(byte[] data, out int width, out int height)
        {
            bool read = PngDecoder.Recognises(data) ? Png(data, out width, out height)
                : JpegDecoder.Recognises(data) ? Jpeg(data, out width, out height)
                : WebPDecoder.Recognises(data) ? WebP(data, out width, out height)
                : GifDecoder.Recognises(data) ? Gif(data, out width, out height)
                : None(out width, out height);
            return read && width > 0 && height > 0 && (long)width * height <= MaxPixels;
        }

        private static bool None(out int width, out int height)
        {
            width = height = 0;
            return false;
        }

        private static bool Png(ReadOnlySpan<byte> data, out int width, out int height)
        {
            if (data.Length < 33 || !data[12..].StartsWith("IHDR"u8))
                return None(out width, out height);
            width = BinaryPrimitives.ReadInt32BigEndian(data[16..]);
            height = BinaryPrimitives.ReadInt32BigEndian(data[20..]);
            return true;
        }

        private static bool Jpeg(ReadOnlySpan<byte> data, out int width, out int height)
        {
            for (int at = 2; at + 9 <= data.Length && data[at] == 0xFF;)
            {
                int marker = data[at + 1];
                if (marker == 0xFF)
                {
                    at++;
                    continue;
                }
                if (marker is 0xC0 or 0xC1 or 0xC2)
                {
                    height = BinaryPrimitives.ReadUInt16BigEndian(data[(at + 5)..]);
                    width = BinaryPrimitives.ReadUInt16BigEndian(data[(at + 7)..]);
                    return true;
                }
                if (marker is 0xC4 or 0xDB or 0xDD or 0xFE or (>= 0xE0 and <= 0xEF))
                    at += 2 + BinaryPrimitives.ReadUInt16BigEndian(data[(at + 2)..]);
                else
                    break;
            }
            return None(out width, out height);
        }

        private static bool WebP(ReadOnlySpan<byte> data, out int width, out int height)
        {
            // Cut short, it is broken (WebPDecoder.Decode).
            if (data.Length < 30 || 8L + BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) > data.Length)
                return None(out width, out height);
            ReadOnlySpan<byte> type = data[12..16], body = data[20..];
            if (type.SequenceEqual("VP8X"u8))
            {
                width = 1 + (body[4] | body[5] << 8 | body[6] << 16);
                height = 1 + (body[7] | body[8] << 8 | body[9] << 16);
                return true;
            }
            if (type.SequenceEqual("VP8L"u8) && body[0] == 0x2F)
            {
                (width, height) = Vp8LDecoder.Size(body);
                return true;
            }
            // RFC 6386 §9.1: a key frame's 3-byte tag, its start code, then two 14-bit sizes under 2 bits of scale each.
            if (type.SequenceEqual("VP8 "u8) && body[3..].StartsWith((ReadOnlySpan<byte>)[0x9D, 0x01, 0x2A]))
            {
                width = BinaryPrimitives.ReadUInt16LittleEndian(body[6..]) & 0x3FFF;
                height = BinaryPrimitives.ReadUInt16LittleEndian(body[8..]) & 0x3FFF;
                return true;
            }
            return None(out width, out height);
        }

        private static bool Gif(ReadOnlySpan<byte> data, out int width, out int height)
        {
            if (data.Length < 13)
                return None(out width, out height);
            (width, height) = (BinaryPrimitives.ReadUInt16LittleEndian(data[6..]), BinaryPrimitives.ReadUInt16LittleEndian(data[8..]));
            int at = 13 + ((data[10] & 0x80) != 0 ? 3 << ((data[10] & 7) + 1) : 0);
            while (at + 1 < data.Length && data[at] == 0x21)
            {
                at += 2;
                while (at < data.Length && data[at] != 0)
                    at += data[at] + 1;
                at++;
            }
            if (at + 10 > data.Length || data[at] != 0x2C)
                return false;
            // The screen grows to its first frame (GifDecoder).
            width = Math.Max(width, BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 1)..]) + BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 5)..]));
            height = Math.Max(height, BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 3)..]) + BinaryPrimitives.ReadUInt16LittleEndian(data[(at + 7)..]));
            return true;
        }
    }
}
