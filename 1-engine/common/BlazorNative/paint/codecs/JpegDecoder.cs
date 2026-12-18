using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;

namespace BlazorNative.Images
{
    /// <summary>
    /// JPEG (ITU-T T.81, JFIF, Adobe's APP14): baseline and extended sequential and progressive Huffman-coded frames of 8-bit
    /// samples, any integral sampling factors, restart intervals, greyscale, RGB, YCbCr, CMYK and YCCK. EXIF and ICC profiles
    /// are ignored: the samples are taken as sRGB. Arithmetic coding, 12-bit samples and lossless frames are not read.
    /// </summary>
    /// <remarks>
    /// Written from the specifications to match Chromium's decode (libjpeg-turbo's defaults): the islow integer IDCT,
    /// triangle ("fancy") upsampling of 2:1 chroma, and JFIF's YCbCr to RGB in 16-bit fixed point; a file that ends early
    /// decodes what it holds, the blocks it lacks left at zero (mid grey), as libjpeg does.
    /// </remarks>
    public sealed partial class JpegDecoder
    {
        public static bool Recognises(ReadOnlySpan<byte> data) => data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

        /// <exception cref="InvalidDataException">Not a JPEG this decoder reads.</exception>
        public static DecodedImage Decode(byte[] data)
        {
            if (!Recognises(data))
                throw new InvalidDataException("not a JPEG");
            var decoder = new JpegDecoder(data);
            try
            {
                return decoder.Run();
            }
            finally
            {
                decoder.ReturnBuffers();
            }
        }

        /// <summary>The planes and coefficients go back to the shared pool: a decode keeps only its RGBA.</summary>
        private void ReturnBuffers()
        {
            foreach (Component component in _components ?? [])
            {
                // A frame header that failed part way leaves later components unmade.
                if (component?.Plane != null)
                    ArrayPool<byte>.Shared.Return(component.Plane);
                if (component?.Coefficients != null)
                    ArrayPool<short>.Shared.Return(component.Coefficients);
            }
        }

        /// <summary>A frame component: its sampling, quantisation table and the samples or coefficients decoded for it.</summary>
        private sealed class Component
        {
            public int Id, H, V, QuantTable;
            public int DcTable, AcTable;
            /// <summary>The component's size in samples, as T.81 A.1.1 rounds it up.</summary>
            public int Width, Height;
            /// <summary>Blocks a row and a column, padded to whole MCUs.</summary>
            public int BlocksPerLine, BlocksPerColumn;
            /// <summary>Blocks a row and a column that hold samples: a non-interleaved scan visits only these.</summary>
            public int RealBlocksPerLine, RealBlocksPerColumn;
            /// <summary>Coefficients a block at a time, natural order (progressive frames only); pooled, so longer than the blocks.</summary>
            public short[] Coefficients;
            /// <summary>Samples, <see cref="BlocksPerLine"/> × 8 a row; pooled, so longer than the rows.</summary>
            public byte[] Plane;
            public int DcPredictor;
        }

        private readonly byte[] _data;
        private int _at;
        private readonly ushort[][] _quant = new ushort[4][];
        private readonly HuffmanTable[] _dcTables = new HuffmanTable[4], _acTables = new HuffmanTable[4];
        private Component[] _components;
        private int _width, _height, _hMax, _vMax, _mcusPerLine, _mcusPerColumn, _restartInterval;
        private bool _progressive;
        private int _adobeTransform = -1;
        private bool _jfif;
        /// <summary>The whole MCU rows a sequential frame's data held, when it ended early; −1 when it held them all.</summary>
        private int _mcuRowsDecoded = -1;

        private JpegDecoder(byte[] data) => _data = data;

        private DecodedImage Run()
        {
            _at = 2;
            bool frameSeen = false, scanned = false;
            while (true)
            {
                int marker = NextMarker();
                if (marker < 0 || marker == 0xD9)
                    break;
                if (marker is >= 0xD0 and <= 0xD7 || marker == 0x01)
                    continue;
                if (_at + 2 > _data.Length)
                    break;
                int length = BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(_at));
                if (length < 2)
                    throw new InvalidDataException("a JPEG segment shorter than its length field");
                int end = Math.Min(_at + length, _data.Length);
                ReadOnlySpan<byte> body = _data.AsSpan(_at + 2, end - _at - 2);
                switch (marker)
                {
                    case 0xC0 or 0xC1 or 0xC2:
                        if (frameSeen)
                            throw new InvalidDataException("a JPEG with two frames");
                        Frame(body, marker == 0xC2);
                        frameSeen = true;
                        break;
                    case 0xC3 or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF):
                        throw new InvalidDataException(marker >= 0xC9 ? "an arithmetic-coded JPEG" : marker is 0xC3 or 0xC7 or 0xCB or 0xCF ? "a lossless JPEG" : "a hierarchical JPEG");
                    case 0xC4:
                        HuffmanTables(body);
                        break;
                    case 0xDB:
                        QuantTables(body);
                        break;
                    case 0xDD:
                        if (body.Length < 2)
                            throw new InvalidDataException("a short JPEG DRI");
                        _restartInterval = BinaryPrimitives.ReadUInt16BigEndian(body);
                        break;
                    case 0xE0:
                        _jfif |= body.StartsWith("JFIF\0"u8);
                        break;
                    case 0xEE:
                        if (body.Length >= 12 && body.StartsWith("Adobe"u8))
                            _adobeTransform = body[11];
                        break;
                    case 0xDA:
                        if (!frameSeen)
                            throw new InvalidDataException("a JPEG scan before its frame");
                        _at = end;
                        Scan(body);
                        scanned = true;
                        continue;
                }
                _at = end;
            }
            if (!scanned)
                throw new InvalidDataException("a JPEG without image data");
            if (_progressive)
            {
                foreach (Component component in _components)
                    TransformCoefficients(component);
            }
            return new DecodedImage(_width, _height, Output());
        }

        /// <summary>The next marker's code, <see cref="_at"/> past it; −1 at the end of the data. Fill bytes and stray data are passed over.</summary>
        private int NextMarker()
        {
            while (_at + 1 < _data.Length)
            {
                if (_data[_at] == 0xFF && _data[_at + 1] is not 0x00 and not 0xFF)
                {
                    _at += 2;
                    return _data[_at - 1];
                }
                _at++;
            }
            return -1;
        }

        private void Frame(ReadOnlySpan<byte> body, bool progressive)
        {
            if (body.Length < 6)
                throw new InvalidDataException("a short JPEG frame header");
            if (body[0] != 8)
                throw new InvalidDataException($"a JPEG of {body[0]}-bit samples");
            _height = BinaryPrimitives.ReadUInt16BigEndian(body[1..]);
            _width = BinaryPrimitives.ReadUInt16BigEndian(body[3..]);
            int count = body[5];
            if (_width == 0 || _height == 0)
                throw new InvalidDataException("a JPEG without a size (DNL is not read)");
            if ((long)_width * _height > 1 << 26)
                throw new InvalidDataException($"a JPEG of {_width}x{_height}");
            if (count is not (1 or 3 or 4) || body.Length < 6 + 3 * count)
                throw new InvalidDataException($"a JPEG of {count} components");
            _progressive = progressive;
            _components = new Component[count];
            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> c = body.Slice(6 + 3 * i, 3);
                var component = new Component { Id = c[0], H = c[1] >> 4, V = c[1] & 15, QuantTable = c[2] };
                if (component.H is < 1 or > 4 || component.V is < 1 or > 4 || component.QuantTable > 3)
                    throw new InvalidDataException("a JPEG component's sampling factors or table out of range");
                _components[i] = component;
                _hMax = Math.Max(_hMax, component.H);
                _vMax = Math.Max(_vMax, component.V);
            }
            _mcusPerLine = (_width + 8 * _hMax - 1) / (8 * _hMax);
            _mcusPerColumn = (_height + 8 * _vMax - 1) / (8 * _vMax);
            foreach (Component component in _components)
            {
                if (_hMax % component.H != 0 || _vMax % component.V != 0)
                    throw new InvalidDataException("a JPEG with fractional sampling factors");
                component.Width = (_width * component.H + _hMax - 1) / _hMax;
                component.Height = (_height * component.V + _vMax - 1) / _vMax;
                component.RealBlocksPerLine = (component.Width + 7) / 8;
                component.RealBlocksPerColumn = (component.Height + 7) / 8;
                component.BlocksPerLine = _mcusPerLine * component.H;
                component.BlocksPerColumn = _mcusPerColumn * component.V;
                int samples = component.BlocksPerLine * component.BlocksPerColumn * 64;
                component.Plane = ArrayPool<byte>.Shared.Rent(samples);
                if (progressive)
                {
                    component.Coefficients = ArrayPool<short>.Shared.Rent(samples);
                    component.Coefficients.AsSpan(0, samples).Clear();
                }
                else
                    component.Plane.AsSpan(0, samples).Fill(128); // a block the data never reaches is mid grey, as all-zero coefficients make it
            }
        }

        private void QuantTables(ReadOnlySpan<byte> body)
        {
            while (body.Length > 0)
            {
                int precision = body[0] >> 4, id = body[0] & 15;
                int size = precision == 0 ? 64 : 128;
                if (id > 3 || precision > 1 || body.Length < 1 + size)
                    throw new InvalidDataException("a malformed JPEG quantisation table");
                var table = new ushort[64];
                for (int k = 0; k < 64; k++)
                    table[k] = precision == 0 ? body[1 + k] : BinaryPrimitives.ReadUInt16BigEndian(body[(1 + 2 * k)..]);
                _quant[id] = table;
                body = body[(1 + size)..];
            }
        }

        private void HuffmanTables(ReadOnlySpan<byte> body)
        {
            while (body.Length > 0)
            {
                if (body.Length < 17)
                    throw new InvalidDataException("a short JPEG Huffman table");
                int type = body[0] >> 4, id = body[0] & 15;
                if (type > 1 || id > 3)
                    throw new InvalidDataException("a JPEG Huffman table's class or id out of range");
                ReadOnlySpan<byte> counts = body.Slice(1, 16);
                int total = 0;
                foreach (byte n in counts)
                    total += n;
                if (total > 256 || body.Length < 17 + total)
                    throw new InvalidDataException("a malformed JPEG Huffman table");
                var table = new HuffmanTable(counts, body.Slice(17, total));
                (type == 0 ? _dcTables : _acTables)[id] = table;
                body = body[(17 + total)..];
            }
        }

        /// <summary>T.81 Figure A.6: the order a block's coefficients are coded in, as indices of the natural (row-major) order.</summary>
        private static ReadOnlySpan<byte> ZigZag =>
        [
            0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
            35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
            // Past the 64th: a corrupt run that overshoots writes here, not outside the block.
            63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63, 63,
        ];
    }
}
