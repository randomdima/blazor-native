using System;

namespace BlazorNative.Images
{
    internal sealed partial class Vp8Decoder
    {
        // A macroblock is predicted and reconstructed in a work area with its edges around it: luma 17 rows of LumaStride,
        // row 0 the row above (its first byte the corner, then 16 above and 4 above-right), column 0 the column to the left;
        // then U and V, 9 rows of ChromaStride each. Outside the frame the row above reads 127 and the column to the left
        // 129, their corner 127 on the top row and 129 below it (§12.2, §12.3, as libwebp sets them).
        private const int LumaStride = 32, ChromaStride = 16;
        private const int UOffset = 17 * LumaStride, VOffset = UOffset + 9 * ChromaStride;
        private const int WorkSize = VOffset + 9 * ChromaStride;

        private void Reconstruct(int mbX, int mbY, int yMode, byte[] subModes, int uvMode, short[] coefficients, byte[] work)
        {
            Frame frame = _frame;
            Edges(work, 0, LumaStride, 16, frame.Y, frame.YStride, mbX, mbY, true);
            Edges(work, UOffset, ChromaStride, 8, frame.U, frame.UvStride, mbX, mbY, false);
            Edges(work, VOffset, ChromaStride, 8, frame.V, frame.UvStride, mbX, mbY, false);

            if (yMode == BPred)
            {
                // Subblocks on the right edge below the first row take the macroblock's above-right pixels (§12.3).
                for (int row = 4; row <= 12; row += 4)
                    work.AsSpan(17, 4).CopyTo(work.AsSpan(row * LumaStride + 17, 4));
                for (int b = 0; b < 16; b++)
                {
                    int at = (1 + (b >> 2) * 4) * LumaStride + 1 + (b & 3) * 4;
                    PredictSubblock(work, at, subModes[b]);
                    AddResidual(coefficients, b * 16, work, at, LumaStride);
                }
            }
            else
            {
                PredictBlock(work, LumaStride + 1, LumaStride, 16, yMode, mbX > 0, mbY > 0);
                for (int b = 0; b < 16; b++)
                    AddResidual(coefficients, b * 16, work, (1 + (b >> 2) * 4) * LumaStride + 1 + (b & 3) * 4, LumaStride);
            }
            for (int plane = 0; plane < 2; plane++)
            {
                int origin = (plane == 0 ? UOffset : VOffset) + ChromaStride + 1;
                PredictBlock(work, origin, ChromaStride, 8, uvMode, mbX > 0, mbY > 0);
                for (int b = 0; b < 4; b++)
                    AddResidual(coefficients, (16 + plane * 4 + b) * 16, work, origin + (b >> 1) * 4 * ChromaStride + (b & 1) * 4, ChromaStride);
            }

            for (int row = 0; row < 16; row++)
                work.AsSpan((1 + row) * LumaStride + 1, 16).CopyTo(frame.Y.AsSpan((mbY * 16 + row) * frame.YStride + mbX * 16));
            for (int row = 0; row < 8; row++)
            {
                work.AsSpan(UOffset + (1 + row) * ChromaStride + 1, 8).CopyTo(frame.U.AsSpan((mbY * 8 + row) * frame.UvStride + mbX * 8));
                work.AsSpan(VOffset + (1 + row) * ChromaStride + 1, 8).CopyTo(frame.V.AsSpan((mbY * 8 + row) * frame.UvStride + mbX * 8));
            }
        }

        /// <summary>The row above (with the above-right pixels for luma) and the column to the left of a block, from the unfiltered plane or the frame's border values.</summary>
        private void Edges(byte[] work, int origin, int stride, int size, byte[] plane, int planeStride, int mbX, int mbY, bool aboveRight)
        {
            int x = mbX * size, y = mbY * size;
            int width = size + (aboveRight ? 4 : 0);
            if (mbY == 0)
                work.AsSpan(origin, 1 + width).Fill(127);
            else
            {
                int above = (y - 1) * planeStride + x;
                work[origin] = mbX == 0 ? (byte)129 : plane[above - 1];
                plane.AsSpan(above, size).CopyTo(work.AsSpan(origin + 1));
                if (aboveRight)
                {
                    if (mbX < _mbWidth - 1)
                        plane.AsSpan(above + size, 4).CopyTo(work.AsSpan(origin + 1 + size));
                    else
                        work.AsSpan(origin + 1 + size, 4).Fill(plane[above + size - 1]);
                }
            }
            for (int row = 0; row < size; row++)
                work[origin + (1 + row) * stride] = mbX == 0 ? (byte)129 : plane[(y + row) * planeStride + x - 1];
        }

        /// <summary>§12.2: a whole-block mode over a 16×16 luma or 8×8 chroma block at <paramref name="at"/>, its edges above and to the left.</summary>
        private static void PredictBlock(byte[] work, int at, int stride, int size, int mode, bool hasLeft, bool hasAbove)
        {
            int shift = size == 16 ? 4 : 3;
            switch (mode)
            {
                case DcPred:
                {
                    int sum = 0;
                    if (hasAbove)
                        for (int i = 0; i < size; i++)
                            sum += work[at - stride + i];
                    if (hasLeft)
                        for (int i = 0; i < size; i++)
                            sum += work[at + i * stride - 1];
                    int value = hasAbove && hasLeft ? (sum + size) >> (shift + 1)
                        : hasAbove || hasLeft ? (sum + (size >> 1)) >> shift
                        : 128;
                    for (int row = 0; row < size; row++)
                        work.AsSpan(at + row * stride, size).Fill((byte)value);
                    break;
                }
                case VPred:
                    for (int row = 0; row < size; row++)
                        work.AsSpan(at - stride, size).CopyTo(work.AsSpan(at + row * stride));
                    break;
                case HPred:
                    for (int row = 0; row < size; row++)
                        work.AsSpan(at + row * stride, size).Fill(work[at + row * stride - 1]);
                    break;
                default:
                    TrueMotion(work, at, stride, size);
                    break;
            }
        }

        /// <summary>TM_PRED: each pixel its left neighbour plus its above neighbour less the corner, clamped.</summary>
        private static void TrueMotion(byte[] work, int at, int stride, int size)
        {
            int corner = work[at - stride - 1];
            for (int row = 0; row < size; row++)
            {
                int left = work[at + row * stride - 1] - corner;
                for (int column = 0; column < size; column++)
                    work[at + row * stride + column] = Clamp(left + work[at - stride + column]);
            }
        }

        private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);

        private static byte Avg3(int x, int y, int z) => (byte)((x + 2 * y + z + 2) >> 2);

        private static byte Avg2(int x, int y) => (byte)((x + y + 1) >> 1);

        /// <summary>§12.3: a 4×4 subblock's mode, from the 8 pixels above (4 above-right), the 4 to the left and the corner.</summary>
        private static void PredictSubblock(byte[] work, int at, int mode)
        {
            const int S = LumaStride;
            Span<int> a = stackalloc int[8];
            Span<int> l = stackalloc int[4];
            for (int i = 0; i < 8; i++)
                a[i] = work[at - S + i];
            for (int i = 0; i < 4; i++)
                l[i] = work[at + i * S - 1];
            int p = work[at - S - 1];
            // E: the left column bottom to top, the corner, the row above, in one line (§12.3).
            Span<int> e = [l[3], l[2], l[1], l[0], p, a[0], a[1], a[2], a[3]];
            Span<byte> b = stackalloc byte[16];
            switch (mode)
            {
                case BDcPred:
                {
                    int v = 4;
                    for (int i = 0; i < 4; i++)
                        v += a[i] + l[i];
                    b.Fill((byte)(v >> 3));
                    break;
                }
                case BTmPred:
                    for (int r = 0; r < 4; r++)
                        for (int c = 0; c < 4; c++)
                            b[r * 4 + c] = Clamp(l[r] + a[c] - p);
                    break;
                case BVePred:
                    for (int c = 0; c < 4; c++)
                    {
                        byte v = Avg3(c == 0 ? p : a[c - 1], a[c], a[c + 1]);
                        b[c] = b[4 + c] = b[8 + c] = b[12 + c] = v;
                    }
                    break;
                case BHePred:
                    for (int r = 0; r < 4; r++)
                    {
                        byte v = Avg3(r == 0 ? p : l[r - 1], l[r], r == 3 ? l[3] : l[r + 1]);
                        b.Slice(r * 4, 4).Fill(v);
                    }
                    break;
                case 4: // B_LD_PRED
                    for (int r = 0; r < 4; r++)
                        for (int c = 0; c < 4; c++)
                        {
                            int i = r + c;
                            b[r * 4 + c] = i == 6 ? Avg3(a[6], a[7], a[7]) : Avg3(a[i], a[i + 1], a[i + 2]);
                        }
                    break;
                case 5: // B_RD_PRED: a line of slope 1 through E, from (3, 0) up to (0, 3)
                    for (int r = 0; r < 4; r++)
                        for (int c = 0; c < 4; c++)
                        {
                            int i = 4 - r + c;
                            b[r * 4 + c] = Avg3(e[i - 1], e[i], e[i + 1]);
                        }
                    break;
                case 6: // B_VR_PRED
                    b[12] = Avg3(e[1], e[2], e[3]);
                    b[8] = Avg3(e[2], e[3], e[4]);
                    b[13] = b[4] = Avg3(e[3], e[4], e[5]);
                    b[9] = b[0] = Avg2(e[4], e[5]);
                    b[14] = b[5] = Avg3(e[4], e[5], e[6]);
                    b[10] = b[1] = Avg2(e[5], e[6]);
                    b[15] = b[6] = Avg3(e[5], e[6], e[7]);
                    b[11] = b[2] = Avg2(e[6], e[7]);
                    b[7] = Avg3(e[6], e[7], e[8]);
                    b[3] = Avg2(e[7], e[8]);
                    break;
                case 7: // B_VL_PRED
                    b[0] = Avg2(a[0], a[1]);
                    b[4] = Avg3(a[0], a[1], a[2]);
                    b[8] = b[1] = Avg2(a[1], a[2]);
                    b[5] = b[12] = Avg3(a[1], a[2], a[3]);
                    b[9] = b[2] = Avg2(a[2], a[3]);
                    b[13] = b[6] = Avg3(a[2], a[3], a[4]);
                    b[10] = b[3] = Avg2(a[3], a[4]);
                    b[14] = b[7] = Avg3(a[3], a[4], a[5]);
                    b[11] = Avg3(a[4], a[5], a[6]);
                    b[15] = Avg3(a[5], a[6], a[7]);
                    break;
                case 8: // B_HD_PRED
                    b[12] = Avg2(e[0], e[1]);
                    b[13] = Avg3(e[0], e[1], e[2]);
                    b[8] = b[14] = Avg2(e[1], e[2]);
                    b[9] = b[15] = Avg3(e[1], e[2], e[3]);
                    b[10] = b[4] = Avg2(e[2], e[3]);
                    b[11] = b[5] = Avg3(e[2], e[3], e[4]);
                    b[6] = b[0] = Avg2(e[3], e[4]);
                    b[7] = b[1] = Avg3(e[3], e[4], e[5]);
                    b[2] = Avg3(e[4], e[5], e[6]);
                    b[3] = Avg3(e[5], e[6], e[7]);
                    break;
                default: // B_HU_PRED
                    b[0] = Avg2(l[0], l[1]);
                    b[1] = Avg3(l[0], l[1], l[2]);
                    b[2] = b[4] = Avg2(l[1], l[2]);
                    b[3] = b[5] = Avg3(l[1], l[2], l[3]);
                    b[6] = b[8] = Avg2(l[2], l[3]);
                    b[7] = b[9] = Avg3(l[2], l[3], l[3]);
                    b[10] = b[11] = b[12] = b[13] = b[14] = b[15] = (byte)l[3];
                    break;
            }
            for (int r = 0; r < 4; r++)
                b.Slice(r * 4, 4).CopyTo(work.AsSpan(at + r * S));
        }

        // §14.3's inverse DCT: 20091/65536 is √2·cos(π/8) − 1, 35468/65536 is √2·sin(π/8); columns first, then rows, each
        // output rounded by 4 and divided by 8.
        private const int CosPi8Sqrt2Minus1 = 20091, SinPi8Sqrt2 = 35468;

        /// <summary>A block's residual (its 16 coefficients at <paramref name="offset"/>) added to the prediction at <paramref name="at"/>, clamped.</summary>
        private static void AddResidual(short[] coefficients, int offset, byte[] work, int at, int stride)
        {
            ReadOnlySpan<short> input = coefficients.AsSpan(offset, 16);
            bool acZero = true;
            for (int i = 1; i < 16 && acZero; i++)
                acZero = input[i] == 0;
            if (acZero)
            {
                if (input[0] == 0)
                    return;
                int dc = (input[0] + 4) >> 3;
                for (int r = 0; r < 4; r++)
                    for (int c = 0; c < 4; c++)
                        work[at + r * stride + c] = Clamp(work[at + r * stride + c] + dc);
                return;
            }
            Span<int> temp = stackalloc int[16];
            for (int i = 0; i < 4; i++)
            {
                int a1 = input[i] + input[8 + i], b1 = input[i] - input[8 + i];
                int c1 = ((input[4 + i] * SinPi8Sqrt2) >> 16) - (input[12 + i] + ((input[12 + i] * CosPi8Sqrt2Minus1) >> 16));
                int d1 = (input[4 + i] + ((input[4 + i] * CosPi8Sqrt2Minus1) >> 16)) + ((input[12 + i] * SinPi8Sqrt2) >> 16);
                temp[i] = a1 + d1;
                temp[12 + i] = a1 - d1;
                temp[4 + i] = b1 + c1;
                temp[8 + i] = b1 - c1;
            }
            for (int r = 0; r < 4; r++)
            {
                int i0 = temp[r * 4], i1 = temp[r * 4 + 1], i2 = temp[r * 4 + 2], i3 = temp[r * 4 + 3];
                int a1 = i0 + i2, b1 = i0 - i2;
                int c1 = ((i1 * SinPi8Sqrt2) >> 16) - (i3 + ((i3 * CosPi8Sqrt2Minus1) >> 16));
                int d1 = (i1 + ((i1 * CosPi8Sqrt2Minus1) >> 16)) + ((i3 * SinPi8Sqrt2) >> 16);
                int target = at + r * stride;
                work[target] = Clamp(work[target] + ((a1 + d1 + 4) >> 3));
                work[target + 3] = Clamp(work[target + 3] + ((a1 - d1 + 4) >> 3));
                work[target + 1] = Clamp(work[target + 1] + ((b1 + c1 + 4) >> 3));
                work[target + 2] = Clamp(work[target + 2] + ((b1 - c1 + 4) >> 3));
            }
        }

        /// <summary>§15: every macroblock's edges in raster order, the left and inner vertical ones, then the top and inner horizontal ones; the first <paramref name="rows"/> macroblock rows.</summary>
        private void LoopFilter(int rows)
        {
            Frame frame = _frame;
            for (int mbY = 0; mbY < rows; mbY++)
            {
                for (int mbX = 0; mbX < _mbWidth; mbX++)
                {
                    int mb = mbY * _mbWidth + mbX;
                    int level = _mbFilterLevel[mb];
                    if (level == 0)
                        continue;
                    int interior = _mbInteriorLimit[mb], hev = _mbHevThreshold[mb];
                    int mbLimit = (level + 2) * 2 + interior, subLimit = level * 2 + interior;
                    bool inner = _mbInner[mb];
                    int y = mbY * 16 * frame.YStride + mbX * 16, uv = mbY * 8 * frame.UvStride + mbX * 8;
                    int ys = frame.YStride, cs = frame.UvStride;
                    if (_simpleFilter)
                    {
                        if (mbX > 0)
                            SimpleEdge(frame.Y, y, 1, ys, mbLimit);
                        if (inner)
                            for (int i = 4; i < 16; i += 4)
                                SimpleEdge(frame.Y, y + i, 1, ys, subLimit);
                        if (mbY > 0)
                            SimpleEdge(frame.Y, y, ys, 1, mbLimit);
                        if (inner)
                            for (int i = 4; i < 16; i += 4)
                                SimpleEdge(frame.Y, y + i * ys, ys, 1, subLimit);
                        continue;
                    }
                    if (mbX > 0)
                    {
                        MacroblockEdge(frame.Y, y, 1, ys, 16, mbLimit, interior, hev);
                        MacroblockEdge(frame.U, uv, 1, cs, 8, mbLimit, interior, hev);
                        MacroblockEdge(frame.V, uv, 1, cs, 8, mbLimit, interior, hev);
                    }
                    if (inner)
                    {
                        for (int i = 4; i < 16; i += 4)
                            SubblockEdge(frame.Y, y + i, 1, ys, 16, subLimit, interior, hev);
                        SubblockEdge(frame.U, uv + 4, 1, cs, 8, subLimit, interior, hev);
                        SubblockEdge(frame.V, uv + 4, 1, cs, 8, subLimit, interior, hev);
                    }
                    if (mbY > 0)
                    {
                        MacroblockEdge(frame.Y, y, ys, 1, 16, mbLimit, interior, hev);
                        MacroblockEdge(frame.U, uv, cs, 1, 8, mbLimit, interior, hev);
                        MacroblockEdge(frame.V, uv, cs, 1, 8, mbLimit, interior, hev);
                    }
                    if (inner)
                    {
                        for (int i = 4; i < 16; i += 4)
                            SubblockEdge(frame.Y, y + i * ys, ys, 1, 16, subLimit, interior, hev);
                        SubblockEdge(frame.U, uv + 4 * cs, cs, 1, 8, subLimit, interior, hev);
                        SubblockEdge(frame.V, uv + 4 * cs, cs, 1, 8, subLimit, interior, hev);
                    }
                }
            }
        }

        private static int SignedClamp(int v) => Math.Clamp(v, -128, 127);

        /// <summary>§15.2 common_adjust on the pixels across an edge at <paramref name="q"/>: p0 and q0 moved together; the adjustment.</summary>
        private static int CommonAdjust(byte[] plane, int q, int across, bool outerTaps)
        {
            int p1 = plane[q - 2 * across] - 128, p0 = plane[q - across] - 128, q0 = plane[q] - 128, q1 = plane[q + across] - 128;
            int a = SignedClamp((outerTaps ? SignedClamp(p1 - q1) : 0) + 3 * (q0 - p0));
            int b = SignedClamp(a + 3) >> 3;
            a = SignedClamp(a + 4) >> 3;
            plane[q] = (byte)(SignedClamp(q0 - a) + 128);
            plane[q - across] = (byte)(SignedClamp(p0 + b) + 128);
            return a;
        }

        /// <summary>§15.2: the simple filter on <paramref name="count"/> = 16 segments across an edge, <paramref name="along"/> apart.</summary>
        private static void SimpleEdge(byte[] plane, int at, int across, int along, int limit)
        {
            for (int i = 0; i < 16; i++)
            {
                int q = at + i * along;
                if (Math.Abs(plane[q - across] - plane[q]) * 2 + (Math.Abs(plane[q - 2 * across] - plane[q + across]) >> 1) <= limit)
                    CommonAdjust(plane, q, across, true);
            }
        }

        /// <summary>§15.3 filter_yes: the edge difference within <paramref name="edge"/> and every interior step within <paramref name="interior"/>.</summary>
        private static bool FilterYes(byte[] plane, int q, int across, int edge, int interior)
        {
            int p3 = plane[q - 4 * across], p2 = plane[q - 3 * across], p1 = plane[q - 2 * across], p0 = plane[q - across];
            int q0 = plane[q], q1 = plane[q + across], q2 = plane[q + 2 * across], q3 = plane[q + 3 * across];
            return Math.Abs(p0 - q0) * 2 + (Math.Abs(p1 - q1) >> 1) <= edge
                && Math.Abs(p3 - p2) <= interior && Math.Abs(p2 - p1) <= interior && Math.Abs(p1 - p0) <= interior
                && Math.Abs(q3 - q2) <= interior && Math.Abs(q2 - q1) <= interior && Math.Abs(q1 - q0) <= interior;
        }

        private static bool HighEdgeVariance(byte[] plane, int q, int across, int threshold) =>
            Math.Abs(plane[q - 2 * across] - plane[q - across]) > threshold || Math.Abs(plane[q + across] - plane[q]) > threshold;

        /// <summary>§15.3 subblock_filter across an inner edge.</summary>
        private static void SubblockEdge(byte[] plane, int at, int across, int along, int count, int edge, int interior, int hevThreshold)
        {
            for (int i = 0; i < count; i++)
            {
                int q = at + i * along;
                if (!FilterYes(plane, q, across, edge, interior))
                    continue;
                bool hev = HighEdgeVariance(plane, q, across, hevThreshold);
                int p1 = plane[q - 2 * across] - 128, q1 = plane[q + across] - 128;
                int a = (CommonAdjust(plane, q, across, hev) + 1) >> 1;
                if (!hev)
                {
                    plane[q + across] = (byte)(SignedClamp(q1 - a) + 128);
                    plane[q - 2 * across] = (byte)(SignedClamp(p1 + a) + 128);
                }
            }
        }

        /// <summary>§15.3 MBfilter across a macroblock edge: three pixels each side moved by 27, 18 and 9 / 128 of the edge's step.</summary>
        private static void MacroblockEdge(byte[] plane, int at, int across, int along, int count, int edge, int interior, int hevThreshold)
        {
            for (int i = 0; i < count; i++)
            {
                int q = at + i * along;
                if (!FilterYes(plane, q, across, edge, interior))
                    continue;
                if (HighEdgeVariance(plane, q, across, hevThreshold))
                {
                    CommonAdjust(plane, q, across, true);
                    continue;
                }
                int p2 = plane[q - 3 * across] - 128, p1 = plane[q - 2 * across] - 128, p0 = plane[q - across] - 128;
                int q0 = plane[q] - 128, q1 = plane[q + across] - 128, q2 = plane[q + 2 * across] - 128;
                int w = SignedClamp(SignedClamp(p1 - q1) + 3 * (q0 - p0));
                int a = SignedClamp((27 * w + 63) >> 7);
                plane[q] = (byte)(SignedClamp(q0 - a) + 128);
                plane[q - across] = (byte)(SignedClamp(p0 + a) + 128);
                a = SignedClamp((18 * w + 63) >> 7);
                plane[q + across] = (byte)(SignedClamp(q1 - a) + 128);
                plane[q - 2 * across] = (byte)(SignedClamp(p1 + a) + 128);
                a = SignedClamp((9 * w + 63) >> 7);
                plane[q + 2 * across] = (byte)(SignedClamp(q2 - a) + 128);
                plane[q - 3 * across] = (byte)(SignedClamp(p2 + a) + 128);
            }
        }
    }
}
