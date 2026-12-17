using System;
using System.IO;
using System.IO.Compression;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Paint;

namespace BlazorNative.Canvas
{
    /// <summary>
    /// A canvas's bitmap (HTML §4.12.5): premultiplied RGBA, 8 bits a channel, transparent black when made or resized. Shown
    /// by the element it is attached to (<see cref="Attach"/>): what was drawn since the last frame is presented to the
    /// element's <see cref="CanvasImage"/> before the document's next update, one copy of the changed rectangle a frame.
    /// </summary>
    public sealed class CanvasBitmap
    {
        /// <summary>The most pixels a bitmap holds (256 MiB); a larger one is made 0 × 0 and draws nothing.</summary>
        public const long MaxPixels = 1L << 26;

        private byte[] _pixels = [];
        private CanvasImage _shown;
        private int _dirtyX0, _dirtyY0, _dirtyX1, _dirtyY1;     // what changed since the last frame, in pixels; empty when x1 ≤ x0
        private bool _resized;

        public CanvasBitmap(int width, int height) => Resize(width, height);

        /// <summary>A <c>canvas</c> element's bitmap size: its width and height attributes by HTML's rules, 300 × 150 when missing or invalid.</summary>
        public static (int Width, int Height) SizeOf(Element canvas)
            => (Layout.BoxTreeBuilder.CanvasSide(canvas, KnownAtoms.Width, 300), Layout.BoxTreeBuilder.CanvasSide(canvas, KnownAtoms.Height, 150));

        public int Width { get; private set; }
        public int Height { get; private set; }

        /// <summary>The pixels, rows packed, premultiplied RGBA.</summary>
        public ReadOnlySpan<byte> Pixels => _pixels;

        internal byte[] Data => _pixels;

        /// <summary>Changes with every change of the pixels: a reader that copied them knows whether its copy is current.</summary>
        public int Version { get; private set; }

        /// <summary>The bitmap at a new size, every pixel transparent black (setting a canvas's width or height, even to the same value).</summary>
        public void Resize(int width, int height)
        {
            if (width < 0 || height < 0 || (long)width * height > MaxPixels || width > LiveImage.MaxSide || height > LiveImage.MaxSide)
                (width, height) = (0, 0);
            if (width * height * 4 != _pixels.Length)
                _pixels = new byte[width * height * 4];
            else
                Array.Clear(_pixels);
            bool resized = width != Width || height != Height;
            (Width, Height) = (width, height);
            _resized |= resized;
            Changed(0, 0, width, height);
        }

        /// <summary>Shows the bitmap in <paramref name="canvas"/>, a <c>canvas</c> element, from the document's next update.</summary>
        public void Attach(Element canvas)
        {
            _shown = CanvasImage.Of(canvas);
            _shown.Presenting = Present;
            (_dirtyX0, _dirtyY0, _dirtyX1, _dirtyY1) = (0, 0, Width, Height);
            _shown.Resized();
        }

        /// <summary>Pixels in [x0, x1) × [y0, y1) changed: the element shows them from its next frame.</summary>
        internal void Changed(int x0, int y0, int x1, int y1)
        {
            Version++;
            x0 = Math.Max(x0, 0);
            y0 = Math.Max(y0, 0);
            x1 = Math.Min(x1, Width);
            y1 = Math.Min(y1, Height);
            if (x1 <= x0 || y1 <= y0)
            {
                if (_resized)
                    _shown?.Resized();
                return;
            }
            if (_dirtyX1 <= _dirtyX0)
                (_dirtyX0, _dirtyY0, _dirtyX1, _dirtyY1) = (x0, y0, x1, y1);
            else
                (_dirtyX0, _dirtyY0, _dirtyX1, _dirtyY1) = (Math.Min(_dirtyX0, x0), Math.Min(_dirtyY0, y0), Math.Max(_dirtyX1, x1), Math.Max(_dirtyY1, y1));
            if (_resized)
                _shown?.Resized();
            else
                _shown?.Invalidate();
        }

        /// <summary>The element's: the changed rectangle as its frame.</summary>
        private void Present()
        {
            _resized = false;
            if (Width == 0 || Height == 0 || _dirtyX1 <= _dirtyX0)
                return;
            var changed = new PixelRect(_dirtyX0, _dirtyY0, _dirtyX1 - _dirtyX0, _dirtyY1 - _dirtyY0);
            (_dirtyX0, _dirtyX1) = (0, 0);
            _shown.Image.SetFrame(_pixels, Width, Height, Width * 4, changed);
        }

        /// <summary>
        /// <c>getImageData()</c>'s pixels: the rectangle at (<paramref name="x"/>, <paramref name="y"/>) as straight RGBA into
        /// <paramref name="straight"/> (its rows packed), transparent black outside the bitmap.
        /// </summary>
        public void GetImageData(int x, int y, int width, int height, Span<byte> straight)
        {
            straight.Slice(0, width * height * 4).Clear();
            int left = Math.Max(x, 0), top = Math.Max(y, 0), right = Math.Min(x + width, Width), bottom = Math.Min(y + height, Height);
            for (int row = top; row < bottom; row++)
            {
                for (int column = left; column < right; column++)
                {
                    int from = (row * Width + column) * 4, to = ((row - y) * width + column - x) * 4;
                    int alpha = _pixels[from + 3];
                    if (alpha == 0)
                        continue;
                    for (int c = 0; c < 3; c++)
                        straight[to + c] = (byte)Math.Min(255, (_pixels[from + c] * 255 + alpha / 2) / alpha);
                    straight[to + 3] = (byte)alpha;
                }
            }
        }

        /// <summary>
        /// <c>putImageData()</c>: the dirty rectangle of <paramref name="straight"/> (an image of <paramref name="dataWidth"/> ×
        /// <paramref name="dataHeight"/>, straight RGBA) written at (<paramref name="dx"/>, <paramref name="dy"/>) as it is: no
        /// transform, clip, alpha or compositing. The dirty rectangle is relative to the image, and may be negative in size.
        /// </summary>
        public void PutImageData(ReadOnlySpan<byte> straight, int dataWidth, int dataHeight, int dx, int dy, int dirtyX, int dirtyY, int dirtyWidth, int dirtyHeight)
        {
            if (dirtyWidth < 0)
                (dirtyX, dirtyWidth) = (dirtyX + dirtyWidth, -dirtyWidth);
            if (dirtyHeight < 0)
                (dirtyY, dirtyHeight) = (dirtyY + dirtyHeight, -dirtyHeight);
            int x0 = Math.Max(dirtyX, 0), y0 = Math.Max(dirtyY, 0);
            int x1 = Math.Min(dirtyX + dirtyWidth, dataWidth), y1 = Math.Min(dirtyY + dirtyHeight, dataHeight);
            x0 = Math.Max(x0, -dx);
            y0 = Math.Max(y0, -dy);
            x1 = Math.Min(x1, Width - dx);
            y1 = Math.Min(y1, Height - dy);
            if (x1 <= x0 || y1 <= y0)
                return;
            for (int row = y0; row < y1; row++)
            {
                for (int column = x0; column < x1; column++)
                {
                    int from = (row * dataWidth + column) * 4, to = ((row + dy) * Width + column + dx) * 4;
                    int alpha = straight[from + 3];
                    for (int c = 0; c < 3; c++)
                        _pixels[to + c] = (byte)((straight[from + c] * alpha + 127) / 255);
                    _pixels[to + 3] = (byte)alpha;
                }
            }
            Changed(x0 + dx, y0 + dy, x1 + dx, y1 + dy);
        }

        /// <summary>Straight RGBA premultiplied, rounded.</summary>
        public static void Premultiply(ReadOnlySpan<byte> straight, Span<byte> premultiplied)
        {
            for (int i = 0; i + 3 < straight.Length && i + 3 < premultiplied.Length; i += 4)
            {
                int alpha = straight[i + 3];
                for (int c = 0; c < 3; c++)
                    premultiplied[i + c] = (byte)((straight[i + c] * alpha + 127) / 255);
                premultiplied[i + 3] = (byte)alpha;
            }
        }

        /// <summary>
        /// The bitmap as a PNG (<c>toDataURL()</c>, <c>toBlob()</c>): 8-bit straight RGBA, rows unfiltered, deflated; a 0 × 0
        /// bitmap gives null, for "data:,".
        /// </summary>
        public byte[] EncodePng()
        {
            if (Width == 0 || Height == 0)
                return null;
            var straight = new byte[Width * Height * 4];
            GetImageData(0, 0, Width, Height, straight);
            var raw = new MemoryStream();
            using (var zlib = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
            {
                for (int row = 0; row < Height; row++)
                {
                    zlib.WriteByte(0);
                    zlib.Write(straight, row * Width * 4, Width * 4);
                }
            }
            var png = new MemoryStream();
            png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
            Span<byte> header = stackalloc byte[13];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, Width);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header[4..], Height);
            (header[8], header[9], header[10], header[11], header[12]) = (8, 6, 0, 0, 0);
            Chunk(png, "IHDR"u8, header);
            Chunk(png, "IDAT"u8, raw.GetBuffer().AsSpan(0, (int)raw.Length));
            Chunk(png, "IEND"u8, []);
            return png.ToArray();
        }

        private static void Chunk(Stream png, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            Span<byte> word = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
            png.Write(word);
            png.Write(type);
            png.Write(data);
            uint crc = Crc(Crc(0xFFFFFFFF, type), data) ^ 0xFFFFFFFF;
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(word, crc);
            png.Write(word);
        }

        private static readonly uint[] CrcTable = MakeCrcTable();

        private static uint[] MakeCrcTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        private static uint Crc(uint crc, ReadOnlySpan<byte> bytes)
        {
            foreach (byte b in bytes)
                crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            return crc;
        }
    }
}
