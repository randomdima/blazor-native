using System;
using System.Buffers.Binary;
using System.IO;

namespace BlazorNative.Images
{
    /// <summary>
    /// WebP (RFC 9649 §2): the RIFF container's simple lossy (VP8, RFC 6386) and lossless (VP8L) files and the extended
    /// format with an alpha chunk (raw or lossless, with its prediction filters); of an animation, the first frame on its
    /// canvas. ICC profiles and metadata are ignored: the samples are taken as sRGB.
    /// </summary>
    /// <remarks>
    /// A lossy image's chroma is upsampled and converted as Chromium's decoder (libwebp) does by default: each output pixel's
    /// U and V from the four nearest chroma samples weighted 9:3:3:1, then BT.601's limited-range YCbCr to RGB in 14-bit
    /// fixed point (<see cref="YuvRow"/>).
    /// </remarks>
    public static class WebPDecoder
    {
        public static bool Recognises(ReadOnlySpan<byte> data) => data.Length >= 16 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8);

        /// <exception cref="InvalidDataException">Not a WebP this decoder reads.</exception>
        public static DecodedImage Decode(byte[] data)
        {
            if (!Recognises(data))
                throw new InvalidDataException("not a WebP");
            // A file shorter than its RIFF size or a chunk's is cut short: libwebp fails it, so Chromium shows a broken image.
            long riffEnd = 8L + BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4));
            if (riffEnd > data.Length)
                throw new InvalidDataException("a WebP shorter than its RIFF size");
            int end = (int)riffEnd;
            int at = 12;
            (string type, int body, int size) = Chunk(data, ref at, end);
            if (type == "VP8 " || type == "VP8L")
                return Frame(data, type, body, size, -1, 0);
            if (type != "VP8X" || size < 10)
                throw new InvalidDataException($"a WebP starting with a '{type}' chunk");
            int canvasWidth = 1 + (data[body + 4] | data[body + 5] << 8 | data[body + 6] << 16);
            int canvasHeight = 1 + (data[body + 7] | data[body + 8] << 8 | data[body + 9] << 16);
            if ((long)canvasWidth * canvasHeight > 1 << 26)
                throw new InvalidDataException($"a WebP canvas of {canvasWidth}x{canvasHeight}");
            int alpha = -1, alphaSize = 0;
            while (at < end)
            {
                (type, body, size) = Chunk(data, ref at, end);
                switch (type)
                {
                    case "ALPH":
                        (alpha, alphaSize) = (body, size);
                        break;
                    case "VP8 " or "VP8L":
                    {
                        DecodedImage image = Frame(data, type, body, size, alpha, alphaSize);
                        return image.Width == canvasWidth && image.Height == canvasHeight ? image : Place(image, canvasWidth, canvasHeight, 0, 0);
                    }
                    case "ANMF":
                    {
                        // The first frame, on a transparent canvas (§2.7.1.1); the background colour is a hint browsers do not take.
                        if (size < 16)
                            throw new InvalidDataException("a short WebP animation frame");
                        int x = 2 * (data[body] | data[body + 1] << 8 | data[body + 2] << 16);
                        int y = 2 * (data[body + 3] | data[body + 4] << 8 | data[body + 5] << 16);
                        int frameAt = body + 16, frameEnd = body + size, frameAlpha = -1, frameAlphaSize = 0;
                        while (frameAt < frameEnd)
                        {
                            (string sub, int subBody, int subSize) = Chunk(data, ref frameAt, frameEnd);
                            if (sub == "ALPH")
                                (frameAlpha, frameAlphaSize) = (subBody, subSize);
                            else if (sub is "VP8 " or "VP8L")
                                return Place(Frame(data, sub, subBody, subSize, frameAlpha, frameAlphaSize), canvasWidth, canvasHeight, x, y);
                        }
                        throw new InvalidDataException("a WebP animation frame without an image");
                    }
                }
            }
            throw new InvalidDataException("a WebP without an image");
        }

        /// <summary>The next chunk's type, body offset and size; <paramref name="at"/> past it and its padding byte.</summary>
        private static (string Type, int Body, int Size) Chunk(byte[] data, ref int at, int end)
        {
            if (at + 8 > end)
                throw new InvalidDataException("a WebP chunk header past the end");
            string type = System.Text.Encoding.ASCII.GetString(data, at, 4);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at + 4));
            int body = at + 8;
            if (body + (long)size > end)
                throw new InvalidDataException($"a WebP '{type}' chunk runs past the end");
            at = (int)Math.Min(end, body + (long)size + (size & 1));
            return (type, body, (int)size);
        }

        private static DecodedImage Place(DecodedImage frame, int canvasWidth, int canvasHeight, int x, int y)
        {
            var rgba = new byte[canvasWidth * canvasHeight * 4];
            int width = Math.Min(frame.Width, canvasWidth - x);
            for (int row = 0; row < frame.Height && y + row < canvasHeight; row++)
            {
                if (width > 0)
                    frame.Rgba.AsSpan(row * frame.Width * 4, width * 4).CopyTo(rgba.AsSpan(((y + row) * canvasWidth + x) * 4));
            }
            return new DecodedImage(canvasWidth, canvasHeight, rgba);
        }

        private static DecodedImage Frame(byte[] data, string type, int body, int size, int alpha, int alphaSize)
        {
            if (type == "VP8L")
            {
                (int width, int height, uint[] argb) = Vp8LDecoder.Decode(data, body, body + size);
                var rgba = new byte[width * height * 4];
                for (int i = 0; i < argb.Length; i++)
                {
                    uint p = argb[i];
                    (rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]) = ((byte)(p >> 16), (byte)(p >> 8), (byte)p, (byte)(p >> 24));
                }
                return new DecodedImage(width, height, rgba);
            }
            Vp8Decoder.Frame frame = Vp8Decoder.Decode(data, body, body + size);
            try
            {
                byte[] pixels = Rgba(frame);
                if (alpha >= 0 && alphaSize > 0)
                    Alpha(data, alpha, alphaSize, frame.Width, frame.Height, pixels);
                pixels.AsSpan(frame.VisibleRows * frame.Width * 4).Clear();
                return new DecodedImage(frame.Width, frame.Height, pixels);
            }
            finally
            {
                frame.Return();
            }
        }

        /// <summary>§2.7.1.2: the ALPH chunk's values, raw or lossless-coded in green, unfiltered, into the image's alpha.</summary>
        private static void Alpha(byte[] data, int at, int size, int width, int height, byte[] rgba)
        {
            int header = data[at];
            int compression = header & 3, filter = header >> 2 & 3;
            var values = new byte[width * height];
            if (compression == 0)
            {
                if (size - 1 < values.Length)
                    throw new InvalidDataException("a WebP alpha chunk shorter than its image");
                data.AsSpan(at + 1, values.Length).CopyTo(values);
            }
            else if (compression == 1)
            {
                uint[] argb = Vp8LDecoder.DecodeStream(data, at + 1, at + size, width, height);
                for (int i = 0; i < values.Length; i++)
                    values[i] = (byte)(argb[i] >> 8);
            }
            else
                throw new InvalidDataException($"a WebP alpha chunk of compression {compression}");
            if (filter != 0)
                Unfilter(values, width, height, filter);
            for (int i = 0; i < values.Length; i++)
                rgba[i * 4 + 3] = values[i];
        }

        /// <summary>
        /// Each value plus its prediction (§2.7.1.2): the left neighbour (1), the one above (2) or their gradient clamped (3);
        /// the first row predicts from the left, the first column from above, the first value from 0.
        /// </summary>
        private static void Unfilter(byte[] values, int width, int height, int filter)
        {
            for (int x = 1; x < width; x++)
                values[x] += values[x - 1];
            for (int y = 1; y < height; y++)
            {
                int row = y * width;
                values[row] += values[row - width];
                for (int x = 1; x < width; x++)
                {
                    int i = row + x;
                    int predicted = filter switch
                    {
                        1 => values[i - 1],
                        2 => values[i - width],
                        _ => Math.Clamp(values[i - 1] + values[i - width] - values[i - width - 1], 0, 255),
                    };
                    values[i] = (byte)(values[i] + predicted);
                }
            }
        }

        /// <summary>
        /// The frame as opaque RGBA. Each pair of luma rows takes its chroma from the chroma rows above and below the pair's
        /// boundary; the first and last luma rows (and columns) take the edge chroma row (column) twice.
        /// </summary>
        private static byte[] Rgba(Vp8Decoder.Frame frame)
        {
            int width = frame.Width, height = frame.Height, chromaWidth = (width + 1) >> 1;
            var rgba = new byte[width * height * 4];
            var u = new byte[width];
            var v = new byte[width];
            for (int y = 0; y < frame.VisibleRows; y++)
            {
                // Luma row y lies between chroma rows (y − 1) / 2 and (y + 1) / 2, a quarter from the nearer.
                int near = y >> 1, far = (y & 1) == 0 ? Math.Max(near - 1, 0) : Math.Min(near + 1, (height - 1) >> 1);
                if (y == 0 || (y == height - 1 && (height & 1) == 0))
                    far = near;
                UpsampleRow(frame.U.AsSpan(near * frame.UvStride, chromaWidth), frame.U.AsSpan(far * frame.UvStride, chromaWidth), u, width);
                UpsampleRow(frame.V.AsSpan(near * frame.UvStride, chromaWidth), frame.V.AsSpan(far * frame.UvStride, chromaWidth), v, width);
                YuvRow(frame.Y.AsSpan(y * frame.YStride, width), u, v, rgba.AsSpan(y * width * 4, width * 4));
            }
            return rgba;
        }

        /// <summary>
        /// One output row of a chroma plane at luma resolution: 9/16 of the nearest sample, 3/16 of the next one across and of
        /// the next one down, 1/16 of the diagonal. libwebp sums the four, adds 8 and takes an eighth of it with the two near
        /// neighbours counted three times (or the near sample and the diagonal, by side), then averages that with the nearest
        /// sample, each step truncating; that rounding is kept, as Chromium shows it.
        /// </summary>
        private static void UpsampleRow(ReadOnlySpan<byte> near, ReadOnlySpan<byte> far, Span<byte> output, int width)
        {
            output[0] = (byte)((3 * near[0] + far[0] + 2) >> 2);
            int pairs = (width - 1) >> 1;
            for (int x = 1; x <= pairs; x++)
            {
                int nearLeft = near[x - 1], nearRight = near[x], farLeft = far[x - 1], farRight = far[x];
                int sum = nearLeft + nearRight + farLeft + farRight + 8;
                int leftEstimate = (sum + 2 * (nearRight + farLeft)) >> 3, rightEstimate = (sum + 2 * (nearLeft + farRight)) >> 3;
                output[2 * x - 1] = (byte)((leftEstimate + nearLeft) >> 1);
                output[2 * x] = (byte)((rightEstimate + nearRight) >> 1);
            }
            if ((width & 1) == 0)
                output[width - 1] = (byte)((3 * near[pairs] + far[pairs] + 2) >> 2);
        }

        // BT.601 limited range: R = 1.164 (Y − 16) + 1.596 (V − 128), G = 1.164 (Y − 16) − 0.392 (U − 128) − 0.813 (V − 128),
        // B = 1.164 (Y − 16) + 2.017 (U − 128); the factors are 255/219 for luma and 255/224 times JFIF's 1.402, 0.344136,
        // 0.714136 and 1.772 for chroma. Each product is in 14 fraction bits then shifted down by 8 (MultHi), the offsets
        // gather −16 and −128 likewise with ½ for rounding, and the sum keeps 6 fraction bits. G's offset is libwebp's 8708,
        // one below this derivation's 8709: Chromium's pixels hold to it.
        private const int YScale = 19077, VToR = 26149, UToG = 6419, VToG = 13320, UToB = 33050;
        private const int ROffset = -14234, GOffset = 8708, BOffset = -17685;

        private static int MultHi(int value, int factor) => (value * factor) >> 8;

        private static byte Clip(int value) => (value & ~16383) == 0 ? (byte)(value >> 6) : value < 0 ? (byte)0 : (byte)255;

        private static void YuvRow(ReadOnlySpan<byte> luma, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, Span<byte> rgba)
        {
            for (int x = 0; x < luma.Length; x++)
            {
                int y = MultHi(luma[x], YScale);
                rgba[x * 4] = Clip(y + MultHi(v[x], VToR) + ROffset);
                rgba[x * 4 + 1] = Clip(y - MultHi(u[x], UToG) - MultHi(v[x], VToG) + GOffset);
                rgba[x * 4 + 2] = Clip(y + MultHi(u[x], UToB) + BOffset);
                rgba[x * 4 + 3] = 255;
            }
        }
    }
}
