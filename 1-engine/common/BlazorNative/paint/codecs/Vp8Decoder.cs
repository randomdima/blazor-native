using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;

namespace BlazorNative.Images
{
    /// <summary>
    /// A VP8 key frame (RFC 6386), WebP's lossy bitstream: the frame header, segments, the intra modes, the DCT and WHT
    /// tokens, prediction and reconstruction, and both loop filters. The result is the frame's Y, U and V planes, unfiltered
    /// samples first, filtered once the whole frame is reconstructed (§15: prediction reads unfiltered neighbours).
    /// </summary>
    internal sealed partial class Vp8Decoder
    {
        /// <summary>The frame's planes, each padded to whole macroblocks; from the shared pool, given back by <see cref="Return"/>.</summary>
        public sealed class Frame
        {
            public int Width, Height, YStride, UvStride;
            public byte[] Y, U, V;
            /// <summary>The rows libwebp would have shown when the data ends early (all of them otherwise); the rest are transparent.</summary>
            public int VisibleRows;

            public void Return()
            {
                foreach (byte[] plane in (byte[][])[Y, U, V])
                    if (plane != null)
                        ArrayPool<byte>.Shared.Return(plane);
                (Y, U, V) = (null, null, null);
            }
        }

        /// <summary>The boolean entropy decoder of §7: a 64-bit window whose top byte is compared against each split.</summary>
        private struct BoolDecoder
        {
            private byte[] _data;
            private int _at, _end;
            private ulong _value;
            /// <summary>Valid bits in <see cref="_value"/> below its top 8; negative when the top byte is not whole.</summary>
            private int _count;
            private uint _range;
            /// <summary>Bytes made up past the end, at the bottom of the window.</summary>
            private int _madeUp;

            /// <summary>Whether a bit past the data has been read: the frame is cut short (libwebp then fails the image).</summary>
            public bool PastEnd;

            public BoolDecoder(byte[] data, int start, int end)
            {
                (_data, _at, _end, _value, _count, _range, _madeUp, PastEnd) = (data, start, end, 0, -8, 255, 0, false);
                Fill();
            }

            /// <summary>Bytes past the end read as zeros.</summary>
            private void Fill()
            {
                for (int shift = 48 - _count; shift >= 0; shift -= 8)
                {
                    ulong b = 0;
                    if (_at < _end)
                        b = _data[_at++];
                    else
                        _madeUp++;
                    _value |= b << shift;
                    _count += 8;
                }
            }

            public bool Read(int probability)
            {
                if (_count < 0)
                    Fill();
                // The top byte compared holds made-up bits once fewer real ones are left.
                if (_count < _madeUp * 8)
                    PastEnd = true;
                uint split = 1 + (((_range - 1) * (uint)probability) >> 8);
                ulong bigSplit = (ulong)split << 56;
                bool bit;
                if (_value >= bigSplit)
                {
                    _range -= split;
                    _value -= bigSplit;
                    bit = true;
                }
                else
                {
                    _range = split;
                    bit = false;
                }
                int shift = BitOperations.LeadingZeroCount(_range) - 24;
                _range <<= shift;
                _value <<= shift;
                _count -= shift;
                return bit;
            }

            public int Literal(int bits)
            {
                int value = 0;
                while (bits-- > 0)
                    value = value << 1 | (Read(128) ? 1 : 0);
                return value;
            }

            /// <summary>A magnitude of <paramref name="bits"/> bits then its sign, when its flag is set; 0 otherwise.</summary>
            public int OptionalSigned(int bits)
            {
                if (!Read(128))
                    return 0;
                int value = Literal(bits);
                return Read(128) ? -value : value;
            }

            /// <summary>§8.1's tree walk: a node's two children at i and i + 1, a leaf ≤ 0 as its negated value.</summary>
            public int Tree(ReadOnlySpan<sbyte> tree, ReadOnlySpan<byte> probabilities)
            {
                int i = 0;
                while ((i = tree[i + (Read(probabilities[i >> 1]) ? 1 : 0)]) > 0)
                {
                }
                return -i;
            }
        }

        private const int DcPred = 0, VPred = 1, HPred = 2, TmPred = 3, BPred = 4;
        private const int BDcPred = 0, BTmPred = 1, BVePred = 2, BHePred = 3;

        private readonly byte[] _data;
        private int _width, _height, _mbWidth, _mbHeight;
        private BoolDecoder _header;
        private BoolDecoder[] _partitions;

        private bool _segmentation, _updateSegmentMap, _segmentAbsolute;
        private readonly sbyte[] _segmentQuant = new sbyte[4], _segmentFilter = new sbyte[4];
        private readonly byte[] _segmentProbabilities = [255, 255, 255];
        private bool _simpleFilter;
        private int _filterLevel, _sharpness;
        private bool _filterDeltas;
        private readonly int[] _refDeltas = new int[4], _modeDeltas = new int[4];
        private bool _skipEnabled;
        private int _skipProbability;
        private readonly byte[] _coefficientProbabilities = Vp8Tables.DefaultCoefficientProbabilities.ToArray();

        /// <summary>By segment: the dequantisation factors (§14.1), DC then AC for Y1, Y2 and UV.</summary>
        private readonly int[,] _quant = new int[4, 6];

        /// <summary>By macroblock: the filter level, interior limit and high-variance threshold, and whether its inner edges are filtered.</summary>
        private byte[] _mbFilterLevel, _mbInteriorLimit, _mbHevThreshold;
        private bool[] _mbInner;

        private Frame _frame;

        private Vp8Decoder(byte[] data) => _data = data;

        /// <summary>The key frame in <paramref name="data"/>[<paramref name="start"/>..<paramref name="end"/>].</summary>
        /// <exception cref="InvalidDataException">Not a VP8 key frame this decoder reads.</exception>
        public static Frame Decode(byte[] data, int start, int end) => new Vp8Decoder(data).Run(start, end);

        /// <summary>The frame's size from its header, without decoding it.</summary>
        public static (int Width, int Height) Size(ReadOnlySpan<byte> data)
        {
            if (data.Length < 10 || (data[0] & 1) != 0 || data[3] != 0x9D || data[4] != 0x01 || data[5] != 0x2A)
                throw new InvalidDataException("not a VP8 key frame");
            return (BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) & 0x3FFF);
        }

        private Frame Run(int start, int end)
        {
            ReadOnlySpan<byte> data = _data.AsSpan(start, end - start);
            (_width, _height) = Size(data);
            uint tag = (uint)(data[0] | data[1] << 8 | data[2] << 16);
            int version = (int)(tag >> 1 & 7), firstPartition = (int)(tag >> 5);
            if (version > 3 || (tag >> 4 & 1) == 0)
                throw new InvalidDataException($"a VP8 frame of version {version}, or not shown");
            if (_width == 0 || _height == 0 || (long)_width * _height > 1 << 26)
                throw new InvalidDataException($"a VP8 frame of {_width}x{_height}");
            int at = start + 10;
            if (at + firstPartition > end)
                throw new InvalidDataException("a VP8 frame's first partition runs past its data");
            _mbWidth = (_width + 15) >> 4;
            _mbHeight = (_height + 15) >> 4;
            _header = new BoolDecoder(_data, at, at + firstPartition);
            FrameHeader();
            Partitions(at + firstPartition, end);
            _frame = new Frame { Width = _width, Height = _height, YStride = _mbWidth * 16, UvStride = _mbWidth * 8 };
            _frame.Y = ArrayPool<byte>.Shared.Rent(_frame.YStride * _mbHeight * 16);
            _frame.U = ArrayPool<byte>.Shared.Rent(_frame.UvStride * _mbHeight * 8);
            _frame.V = ArrayPool<byte>.Shared.Rent(_frame.UvStride * _mbHeight * 8);
            int count = _mbWidth * _mbHeight;
            (_mbFilterLevel, _mbInteriorLimit, _mbHevThreshold, _mbInner) = (new byte[count], new byte[count], new byte[count], new bool[count]);
            try
            {
                int rows = Macroblocks();
                if (_filterLevel > 0)
                    LoopFilter(rows);
                _frame.VisibleRows = Visible(rows);
            }
            catch
            {
                _frame.Return();
                throw;
            }
            return _frame;
        }

        /// <summary>§9.2–§9.11, §19.2: the key frame's header, from the first partition.</summary>
        private void FrameHeader()
        {
            ref BoolDecoder d = ref _header;
            d.Literal(1); // colour space: only 0 is defined
            d.Literal(1); // clamping: the decoder clamps either way
            _segmentation = d.Read(128);
            if (_segmentation)
            {
                _updateSegmentMap = d.Read(128);
                if (d.Read(128))
                {
                    _segmentAbsolute = d.Read(128);
                    for (int i = 0; i < 4; i++)
                        _segmentQuant[i] = (sbyte)d.OptionalSigned(7);
                    for (int i = 0; i < 4; i++)
                        _segmentFilter[i] = (sbyte)d.OptionalSigned(6);
                }
                if (_updateSegmentMap)
                {
                    for (int i = 0; i < 3; i++)
                        _segmentProbabilities[i] = (byte)(d.Read(128) ? d.Literal(8) : 255);
                }
            }
            _simpleFilter = d.Read(128);
            _filterLevel = d.Literal(6);
            _sharpness = d.Literal(3);
            _filterDeltas = d.Read(128);
            if (_filterDeltas && d.Read(128))
            {
                for (int i = 0; i < 4; i++)
                    _refDeltas[i] = d.OptionalSigned(6);
                for (int i = 0; i < 4; i++)
                    _modeDeltas[i] = d.OptionalSigned(6);
            }
            _partitionCountLog2 = d.Literal(2);
            int baseQuant = d.Literal(7);
            int yDc = d.OptionalSigned(4), y2Dc = d.OptionalSigned(4), y2Ac = d.OptionalSigned(4), uvDc = d.OptionalSigned(4), uvAc = d.OptionalSigned(4);
            for (int s = 0; s < 4; s++)
            {
                int q = _segmentation ? _segmentAbsolute ? _segmentQuant[s] : baseQuant + _segmentQuant[s] : baseQuant;
                _quant[s, 0] = Vp8Tables.DcQuant[Math.Clamp(q + yDc, 0, 127)];
                _quant[s, 1] = Vp8Tables.AcQuant[Math.Clamp(q, 0, 127)];
                _quant[s, 2] = Vp8Tables.DcQuant[Math.Clamp(q + y2Dc, 0, 127)] * 2;
                _quant[s, 3] = Math.Max(8, Vp8Tables.AcQuant[Math.Clamp(q + y2Ac, 0, 127)] * 155 / 100);
                _quant[s, 4] = Math.Min(132, (int)Vp8Tables.DcQuant[Math.Clamp(q + uvDc, 0, 127)]);
                _quant[s, 5] = Vp8Tables.AcQuant[Math.Clamp(q + uvAc, 0, 127)];
            }
            d.Literal(1); // refresh_entropy_probs: one frame, nothing to keep
            ReadOnlySpan<byte> updates = Vp8Tables.CoefficientUpdateProbabilities;
            for (int i = 0; i < updates.Length; i++)
            {
                if (d.Read(updates[i]))
                    _coefficientProbabilities[i] = (byte)d.Literal(8);
            }
            _skipEnabled = d.Read(128);
            _skipProbability = _skipEnabled ? d.Literal(8) : 0;
        }

        private int _partitionCountLog2;

        /// <summary>§9.5: the DCT partitions after the first, their sizes (but the last's) in 3 bytes each before them.</summary>
        private void Partitions(int at, int end)
        {
            int count = 1 << _partitionCountLog2;
            int sizes = at, data = at + 3 * (count - 1);
            if (data > end)
                throw new InvalidDataException("a VP8 frame's partition sizes run past its data");
            _partitions = new BoolDecoder[count];
            for (int p = 0; p < count; p++)
            {
                int size = p < count - 1 ? _data[sizes + 3 * p] | _data[sizes + 3 * p + 1] << 8 | _data[sizes + 3 * p + 2] << 16 : end - data;
                // A partition cut short ends at the data's end; decoding stops where it reads past it (Macroblocks).
                int partitionEnd = Math.Min(end, data + size);
                _partitions[p] = new BoolDecoder(_data, Math.Min(data, end), partitionEnd);
                data = partitionEnd;
            }
        }

        /// <summary>The per-macroblock state the next macroblock's contexts read.</summary>
        private byte[] _aboveModes, _leftModes = new byte[4];
        private byte[] _aboveNonZero, _leftNonZero = new byte[9];

        /// <summary>
        /// The macroblock rows decoded: all of them, or those before the one whose tokens run past their partition's end, where
        /// decoding stops (libwebp's incremental decoder, which Chromium uses, keeps the rows decoded so far).
        /// </summary>
        private int Macroblocks()
        {
            _aboveModes = new byte[_mbWidth * 4];
            _aboveNonZero = new byte[_mbWidth * 9];
            var coefficients = new short[25 * 16];
            var modes = new byte[16];
            var work = new byte[WorkSize];
            for (int mbY = 0; mbY < _mbHeight; mbY++)
            {
                ref BoolDecoder tokens = ref _partitions[mbY & (_partitions.Length - 1)];
                Array.Clear(_leftModes);
                Array.Clear(_leftNonZero);
                for (int mbX = 0; mbX < _mbWidth; mbX++)
                {
                    int segment = _updateSegmentMap ? (_header.Read(_segmentProbabilities[0])
                        ? 2 + (_header.Read(_segmentProbabilities[2]) ? 1 : 0) : (_header.Read(_segmentProbabilities[1]) ? 1 : 0)) : 0;
                    bool skip = _skipEnabled && _header.Read(_skipProbability);
                    int yMode = IntraModes(mbX, modes);
                    int uvMode = !_header.Read(142) ? DcPred : !_header.Read(114) ? VPred : !_header.Read(183) ? HPred : TmPred;

                    bool hasY2 = yMode != BPred;
                    bool anyCoefficients = false;
                    Array.Clear(coefficients);
                    if (!skip)
                        anyCoefficients = Residuals(ref tokens, mbX, segment, hasY2, coefficients);
                    else
                    {
                        _aboveNonZero.AsSpan(mbX * 9, 8).Clear();
                        _leftNonZero.AsSpan(0, 8).Clear();
                        if (hasY2)
                            _aboveNonZero[mbX * 9 + 8] = _leftNonZero[8] = 0;
                    }
                    if (_header.PastEnd)
                        throw new InvalidDataException("a VP8 frame's first partition ends early");
                    if (tokens.PastEnd)
                        return mbY;
                    Reconstruct(mbX, mbY, yMode, modes, uvMode, coefficients, work);
                    Filter(mbX + mbY * _mbWidth, segment, yMode, !hasY2 || anyCoefficients);
                }
            }
            return _mbHeight;
        }

        /// <summary>
        /// The rows shown of <paramref name="rows"/> macroblock rows decoded: of a frame cut short, libwebp holds back the rows
        /// the next macroblock row's filtering would still change (2 for the simple filter, 8 for the normal one) and one more
        /// for chroma upsampling, which needs the chroma row below.
        /// </summary>
        private int Visible(int rows)
        {
            if (rows == _mbHeight)
                return _height;
            int held = (_filterLevel == 0 ? 0 : _simpleFilter ? 2 : 8) + 1;
            return Math.Clamp(rows * 16 - held, 0, _height);
        }

        /// <summary>
        /// §11.2–§11.4: the luma mode and, for B_PRED, the 16 subblock modes, each read with the modes above and to its left as
        /// context; a whole-block mode stands for its subblock equivalent in later contexts, and outside the frame is B_DC_PRED.
        /// </summary>
        private int IntraModes(int mbX, byte[] modes)
        {
            ref BoolDecoder d = ref _header;
            int yMode = !d.Read(145) ? BPred : !d.Read(156) ? (!d.Read(163) ? DcPred : VPred) : (!d.Read(128) ? HPred : TmPred);
            Span<byte> above = _aboveModes.AsSpan(mbX * 4, 4);
            if (yMode != BPred)
            {
                byte implied = yMode switch { DcPred => BDcPred, VPred => BVePred, HPred => BHePred, _ => BTmPred };
                above.Fill(implied);
                _leftModes.AsSpan().Fill(implied);
                return yMode;
            }
            ReadOnlySpan<byte> probabilities = Vp8Tables.BModeProbabilities;
            for (int y = 0; y < 4; y++)
            {
                int left = _leftModes[y];
                for (int x = 0; x < 4; x++)
                {
                    int mode = d.Tree(Vp8Tables.BModeTree, probabilities.Slice((above[x] * 10 + left) * 9, 9));
                    modes[y * 4 + x] = (byte)mode;
                    above[x] = (byte)mode;
                    left = mode;
                }
                _leftModes[y] = (byte)left;
            }
            return yMode;
        }

        /// <summary>
        /// §13: the macroblock's coefficients, dequantised: Y2 (when present) at blocks 24's place, then the 16 Y, 4 U and 4 V
        /// blocks in raster order, each 16 in raster order. A block's first token is read with the count of its neighbours above
        /// and to the left that had coefficients as context. Whether any Y, U or V block has a coefficient that is not zero
        /// (Y2 counting through the DCs it gives), as libwebp decides whether a macroblock's inner edges are filtered.
        /// </summary>
        private bool Residuals(ref BoolDecoder d, int mbX, int segment, bool hasY2, short[] coefficients)
        {
            Span<byte> above = _aboveNonZero.AsSpan(mbX * 9, 9);
            Span<byte> left = _leftNonZero;
            bool any = false;
            int first = 0, yType = 3;
            if (hasY2)
            {
                int context = above[8] + left[8];
                int end = Tokens(ref d, 1, context, 0, _quant[segment, 2], _quant[segment, 3], coefficients.AsSpan(24 * 16, 16));
                above[8] = left[8] = (byte)(end > 0 ? 1 : 0);
                (first, yType) = (1, 0);
                InverseWalshHadamard(coefficients);
            }
            for (int y = 0; y < 4; y++)
            {
                int l = left[y];
                for (int x = 0; x < 4; x++)
                {
                    int end = Tokens(ref d, yType, above[x] + l, first, _quant[segment, 0], _quant[segment, 1], coefficients.AsSpan((y * 4 + x) * 16, 16));
                    l = above[x] = (byte)(end > first ? 1 : 0);
                    any |= end > 1 || coefficients[(y * 4 + x) * 16] != 0;
                }
                left[y] = (byte)l;
            }
            for (int plane = 0; plane < 2; plane++)
            {
                for (int y = 0; y < 2; y++)
                {
                    int l = left[4 + plane * 2 + y];
                    for (int x = 0; x < 2; x++)
                    {
                        int end = Tokens(ref d, 2, above[4 + plane * 2 + x] + l, 0, _quant[segment, 4], _quant[segment, 5],
                            coefficients.AsSpan((16 + plane * 4 + y * 2 + x) * 16, 16));
                        l = above[4 + plane * 2 + x] = (byte)(end > 0 ? 1 : 0);
                        any |= end > 1 || coefficients[(16 + plane * 4 + y * 2 + x) * 16] != 0;
                    }
                    left[4 + plane * 2 + y] = (byte)l;
                }
            }
            return any;
        }

        /// <summary>
        /// §13.2–§13.3: one block's tokens from position <paramref name="first"/>, dequantised into raster order. The position
        /// after the last token read (16 when the block runs to its end), which says whether the block had coefficients.
        /// </summary>
        private int Tokens(ref BoolDecoder d, int type, int context, int first, int dcStep, int acStep, Span<short> block)
        {
            ReadOnlySpan<byte> all = _coefficientProbabilities;
            ReadOnlySpan<byte> bands = Vp8Tables.Bands, zigZag = Vp8Tables.ZigZag;
            int n = first;
            ReadOnlySpan<byte> p = all.Slice(((type * 8 + bands[n]) * 3 + context) * 11, 11);
            while (n < 16)
            {
                if (!d.Read(p[0]))
                    return n;
                while (!d.Read(p[1]))
                {
                    if (++n == 16)
                        return 16;
                    p = all.Slice(((type * 8 + bands[n]) * 3) * 11, 11);
                }
                int value, next;
                if (!d.Read(p[2]))
                    (value, next) = (1, 1);
                else
                {
                    if (!d.Read(p[3]))
                        value = !d.Read(p[4]) ? 2 : 3 + (d.Read(p[5]) ? 1 : 0);
                    else if (!d.Read(p[6]))
                        value = !d.Read(p[7]) ? 5 + (d.Read(159) ? 1 : 0) : 7 + (d.Read(165) ? 2 : 0) + (d.Read(145) ? 1 : 0);
                    else
                    {
                        int high = d.Read(p[8]) ? 1 : 0, low = d.Read(p[9 + high]) ? 1 : 0;
                        int category = high * 2 + low;
                        ReadOnlySpan<byte> extra = category switch { 0 => Vp8Tables.Category3, 1 => Vp8Tables.Category4, 2 => Vp8Tables.Category5, _ => Vp8Tables.Category6 };
                        int v = 0;
                        for (int i = 0; extra[i] != 0; i++)
                            v = v + v + (d.Read(extra[i]) ? 1 : 0);
                        value = v + (category switch { 0 => 11, 1 => 19, 2 => 35, _ => 67 });
                    }
                    next = 2;
                }
                if (d.Read(128))
                    value = -value;
                block[zigZag[n]] = (short)(value * (n > 0 ? acStep : dcStep));
                n++;
                if (n < 16)
                    p = all.Slice(((type * 8 + bands[n]) * 3 + next) * 11, 11);
            }
            return 16;
        }

        /// <summary>§14.3: the inverse WHT of the Y2 block (at 24 · 16), each output the DC of a Y block.</summary>
        private static void InverseWalshHadamard(short[] coefficients)
        {
            Span<short> input = coefficients.AsSpan(24 * 16, 16);
            Span<int> work = stackalloc int[16];
            for (int i = 0; i < 4; i++)
            {
                int a1 = input[i] + input[12 + i], b1 = input[4 + i] + input[8 + i];
                int c1 = input[4 + i] - input[8 + i], d1 = input[i] - input[12 + i];
                work[i] = a1 + b1;
                work[4 + i] = c1 + d1;
                work[8 + i] = a1 - b1;
                work[12 + i] = d1 - c1;
            }
            for (int i = 0; i < 4; i++)
            {
                int a1 = work[i * 4] + work[i * 4 + 3], b1 = work[i * 4 + 1] + work[i * 4 + 2];
                int c1 = work[i * 4 + 1] - work[i * 4 + 2], d1 = work[i * 4] - work[i * 4 + 3];
                coefficients[(i * 4) * 16] = (short)((a1 + b1 + 3) >> 3);
                coefficients[(i * 4 + 1) * 16] = (short)((c1 + d1 + 3) >> 3);
                coefficients[(i * 4 + 2) * 16] = (short)((a1 - b1 + 3) >> 3);
                coefficients[(i * 4 + 3) * 16] = (short)((d1 - c1 + 3) >> 3);
            }
        }

        /// <summary>§9.3, §9.6, §15.4: the macroblock's filter level after its segment and deltas, and the limits it derives.</summary>
        private void Filter(int mb, int segment, int yMode, bool inner)
        {
            int level = _filterLevel;
            if (_segmentation)
                level = _segmentAbsolute ? _segmentFilter[segment] : level + _segmentFilter[segment];
            if (_filterDeltas)
            {
                level += _refDeltas[0];
                if (yMode == BPred)
                    level += _modeDeltas[0];
            }
            level = Math.Clamp(level, 0, 63);
            int interior = level;
            if (_sharpness > 0)
            {
                interior >>= _sharpness > 4 ? 2 : 1;
                interior = Math.Min(interior, 9 - _sharpness);
            }
            _mbFilterLevel[mb] = (byte)level;
            _mbInteriorLimit[mb] = (byte)Math.Max(1, interior);
            _mbHevThreshold[mb] = (byte)(level >= 40 ? 2 : level >= 15 ? 1 : 0);
            _mbInner[mb] = inner;
        }
    }
}
