using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;

namespace BlazorNative.Images
{
    /// <summary>A decoded image: straight (not premultiplied) RGBA, 8 bits a channel, rows top to bottom.</summary>
    /// <remarks>
    /// A vector image (<see cref="Vector"/> set) has no pixels: its size is its natural size in CSS px, and it is drawn
    /// through a raster of it at the size it is painted (<see cref="ImageStore.SizedFor"/>). A live image (<see cref="Live"/>
    /// set) has none either: its size is its frame's in device px as of the page's last update, its pixels the renderer's
    /// to read (<see cref="LiveImage.Read"/>). A raster far from the viewport of the document that shows it has its size and
    /// no pixels until it nears it (<see cref="ImageStore.AheadPixels"/>, Memory-Plan.md ME15).
    /// </remarks>
    public sealed class DecodedImage(int width, int height, byte[] rgba)
    {
        public int Width { get; internal set; } = width;
        public int Height { get; internal set; } = height;
        public byte[] Rgba { get; internal set; } = rgba;

        /// <summary>The bytes its pixels can be decoded from again; null where they are kept.</summary>
        internal byte[] Encoded { get; set; }

        public SvgDocument Vector { get; init; }
        public LiveImage Live { get; init; }

        /// <summary>An inline svg's drawing (SVG-Plan.md SV2): a live image its scene sets frames on when sized (<see cref="ImageStore.SizedFor"/>).</summary>
        public SvgScene Scene { get; init; }
    }

    /// <summary>
    /// PNG (ISO/IEC 15948, UI-Engine-Plan.md §4.10): every colour type and bit depth, palettes and tRNS transparency,
    /// Adam7 interlacing; 16-bit samples keep their high byte. Colour management chunks (gAMA, iCCP, sRGB) are ignored: the
    /// samples are taken as sRGB. IDAT is inflated through System.IO.Compression (os.net's shim in the guest).
    /// </summary>
    public static class PngDecoder
    {
        private static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10];

        public static bool Recognises(ReadOnlySpan<byte> data) => data.StartsWith(Signature);

        /// <exception cref="InvalidDataException">Not a PNG this decoder reads.</exception>
        public static DecodedImage Decode(ReadOnlySpan<byte> data)
        {
            if (!Recognises(data))
                throw new InvalidDataException("not a PNG");
            int width = 0, height = 0, depth = 0, colourType = -1, interlace = 0;
            byte[] palette = null, transparency = null;
            int at = 8;
            var compressed = new MemoryStream(IdatLength(data));
            while (at + 12 <= data.Length)
            {
                int length = BinaryPrimitives.ReadInt32BigEndian(data[at..]);
                if (length < 0 || at + 12 + length > data.Length)
                    throw new InvalidDataException("a PNG chunk runs past the end");
                ReadOnlySpan<byte> type = data.Slice(at + 4, 4), body = data.Slice(at + 8, length);
                if (type.SequenceEqual("IHDR"u8))
                {
                    if (length != 13)
                        throw new InvalidDataException($"a PNG header of {length} bytes");
                    width = BinaryPrimitives.ReadInt32BigEndian(body);
                    height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                    (depth, colourType, interlace) = (body[8], body[9], body[12]);
                    if (body[10] != 0 || body[11] != 0)
                        throw new InvalidDataException("unknown PNG compression or filter method");
                }
                else if (type.SequenceEqual("PLTE"u8))
                    palette = body.ToArray();
                else if (type.SequenceEqual("tRNS"u8))
                    transparency = body.ToArray();
                else if (type.SequenceEqual("IDAT"u8))
                    compressed.Write(body);
                else if (type.SequenceEqual("IEND"u8))
                    break;
                at += 12 + length;
            }
            int channels = colourType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new InvalidDataException($"PNG colour type {colourType}") };
            bool depthValid = colourType switch { 0 => depth is 1 or 2 or 4 or 8 or 16, 3 => depth is 1 or 2 or 4 or 8, _ => depth is 8 or 16 };
            if (!depthValid || width <= 0 || height <= 0 || (long)width * height > 1 << 26 || interlace > 1)
                throw new InvalidDataException($"a PNG of {width}x{height}, depth {depth}, colour type {colourType}, interlace {interlace}");
            if (colourType == 3 && palette == null)
                throw new InvalidDataException("a palette PNG without PLTE");

            compressed.Position = 0;
            var format = new Format(colourType, depth, channels, palette, transparency);
            var rgba = new byte[width * height * 4];
            // Scanlines are unfiltered as they are inflated (Memory-Plan.md ME9): inflating the whole image first held its
            // filtered bytes and the stream's doubling copies, 64 MiB of garbage for a 3000x2000 RGB image beside its 23 of pixels.
            using (var inflate = new ZLibStream(compressed, CompressionMode.Decompress))
            {
                try
                {
                    if (interlace == 0)
                        Pass(inflate, format, rgba, width, 0, 0, 1, 1, width, height);
                    else
                    {
                        foreach ((int px, int py, int dx, int dy) in Adam7)
                        {
                            int w = (width - px + dx - 1) / dx, h = (height - py + dy - 1) / dy;
                            if (w > 0 && h > 0)
                                Pass(inflate, format, rgba, width, px, py, dx, dy, w, h);
                        }
                    }
                }
                catch (EndOfStreamException)
                {
                    throw new InvalidDataException("a PNG's image data is short");
                }
            }
            return new DecodedImage(width, height, rgba);
        }

        private sealed record Format(int ColourType, int Depth, int Channels, byte[] Palette, byte[] Transparency);

        // Adam7: seven passes over sub-images, each pixel placed at its pass's origin and step.
        private static readonly (int X, int Y, int Dx, int Dy)[] Adam7 = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];

        /// <summary>A scanline's bytes, its filter byte left out; in a long, as a 16-bit RGBA row of over 33 million pixels passes an int's range.</summary>
        private static long Stride(int width, int bitsPerPixel) => ((long)width * bitsPerPixel + 7) / 8;

        /// <summary>The IDAT chunks' bytes, so the compressed stream is made at its size; chunks are checked as they are read.</summary>
        private static int IdatLength(ReadOnlySpan<byte> data)
        {
            long length = 0;
            for (int at = 8; at + 12 <= data.Length;)
            {
                int chunk = BinaryPrimitives.ReadInt32BigEndian(data[at..]);
                if (chunk < 0 || at + 12L + chunk > data.Length)
                    break;
                if (data.Slice(at + 4, 4).SequenceEqual("IDAT"u8))
                    length += chunk;
                at += 12 + chunk;
            }
            return (int)Math.Min(length, int.MaxValue);
        }

        /// <summary>
        /// Unfilters one (sub-)image's <paramref name="height"/> scanlines of <paramref name="width"/> pixels from
        /// <paramref name="raw"/>, converts each to RGBA and places its pixels at (x0 + i·dx, y0 + j·dy).
        /// </summary>
        /// <remarks><paramref name="raw"/> gives the scanlines, each its filter byte and <see cref="Stride"/> bytes.</remarks>
        private static void Pass(Stream raw, Format format, byte[] rgba, int imageWidth, int x0, int y0, int dx, int dy, int width, int height)
        {
            int bitsPerPixel = format.Channels * format.Depth;
            int stride = (int)Stride(width, bitsPerPixel);
            int bytesPerPixel = Math.Max(1, bitsPerPixel / 8);
            var previous = new byte[stride];
            var row = new byte[stride];
            var converted = new byte[width * 4];
            for (int y = 0; y < height; y++)
            {
                int filter = raw.ReadByte();
                if (filter < 0)
                    throw new EndOfStreamException();
                raw.ReadExactly(row);
                for (int i = 0; i < stride; i++)
                {
                    int left = i >= bytesPerPixel ? row[i - bytesPerPixel] : 0, up = previous[i], upLeft = i >= bytesPerPixel ? previous[i - bytesPerPixel] : 0;
                    row[i] = (byte)(row[i] + filter switch
                    {
                        0 => 0,
                        1 => left,
                        2 => up,
                        3 => (left + up) >> 1,
                        4 => Paeth(left, up, upLeft),
                        _ => throw new InvalidDataException($"PNG filter {filter}"),
                    });
                }
                Convert(format, row, width, converted);
                int target = (y0 + y * dy) * imageWidth + x0;
                if (dx == 1)
                    converted.CopyTo(rgba, target * 4);
                else
                {
                    for (int x = 0; x < width; x++)
                        converted.AsSpan(x * 4, 4).CopyTo(rgba.AsSpan((target + x * dx) * 4));
                }
                (previous, row) = (row, previous);
            }
        }

        /// <summary>A scanline's <paramref name="width"/> pixels as RGBA: samples scaled to 8 bits (16-bit ones keep their high byte), palettes looked up, tRNS applied.</summary>
        private static void Convert(Format format, byte[] row, int width, byte[] rgba)
        {
            int depth = format.Depth, channels = format.Channels;
            byte[] palette = format.Palette, transparency = format.Transparency;
            if (depth == 8 && format.ColourType == 6)
            {
                row.AsSpan(0, width * 4).CopyTo(rgba);
                return;
            }
            for (int index = 0; index < width; index++)
            {
                int target = index * 4;
                int Sample(int channel)
                {
                    if (depth == 8)
                        return row[index * channels + channel];
                    if (depth == 16)
                        return row[(index * channels + channel) * 2];
                    int bit = (index * channels + channel) * depth;
                    return row[bit >> 3] >> (8 - depth - (bit & 7)) & ((1 << depth) - 1);
                }
                int Full(int channel) => depth == 16 ? row[(index * channels + channel) * 2] << 8 | row[(index * channels + channel) * 2 + 1] : Sample(channel);
                switch (format.ColourType)
                {
                    case 0:
                    {
                        int grey = Sample(0), value = depth < 8 ? grey * 255 / ((1 << depth) - 1) : grey;
                        bool clear = transparency is { Length: >= 2 } && Full(0) == BinaryPrimitives.ReadUInt16BigEndian(transparency);
                        (rgba[target], rgba[target + 1], rgba[target + 2], rgba[target + 3]) = ((byte)value, (byte)value, (byte)value, clear ? (byte)0 : (byte)255);
                        break;
                    }
                    case 2:
                    {
                        bool clear = transparency is { Length: >= 6 } && Full(0) == BinaryPrimitives.ReadUInt16BigEndian(transparency)
                                     && Full(1) == BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2)) && Full(2) == BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(4));
                        (rgba[target], rgba[target + 1], rgba[target + 2], rgba[target + 3]) = ((byte)Sample(0), (byte)Sample(1), (byte)Sample(2), clear ? (byte)0 : (byte)255);
                        break;
                    }
                    case 3:
                    {
                        int entry = Sample(0);
                        if (entry * 3 + 2 >= palette.Length)
                            throw new InvalidDataException("a PNG palette index past the palette");
                        (rgba[target], rgba[target + 1], rgba[target + 2]) = (palette[entry * 3], palette[entry * 3 + 1], palette[entry * 3 + 2]);
                        rgba[target + 3] = transparency != null && entry < transparency.Length ? transparency[entry] : (byte)255;
                        break;
                    }
                    case 4:
                        (rgba[target], rgba[target + 1], rgba[target + 2], rgba[target + 3]) = ((byte)Sample(0), (byte)Sample(0), (byte)Sample(0), (byte)Sample(1));
                        break;
                    default:
                        (rgba[target], rgba[target + 1], rgba[target + 2], rgba[target + 3]) = ((byte)Sample(0), (byte)Sample(1), (byte)Sample(2), (byte)Sample(3));
                        break;
                }
            }
        }

        private static int Paeth(int a, int b, int c)
        {
            int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }
    }
}
