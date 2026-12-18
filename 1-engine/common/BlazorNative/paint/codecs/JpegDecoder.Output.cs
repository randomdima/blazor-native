using System;

namespace BlazorNative.Images
{
    public sealed partial class JpegDecoder
    {
        // The inverse DCT in fixed point (T.81 A.3.3), factored as Loeffler, Ligtenberg and Moschytz's 1-D 8-point DCT applied
        // to columns, then rows: 12 multiplications a pass. Constants carry 13 fraction bits, the columns' output 2 more bits
        // than the samples; each pass rounds to nearest. This is the precision libjpeg's default ("islow") method keeps, so the
        // samples match Chromium's to the bit.
        private const int ConstBits = 13, Pass1Bits = 2;
        private const int Fix0_298631336 = 2446, Fix0_390180644 = 3196, Fix0_541196100 = 4433, Fix0_765366865 = 6270;
        private const int Fix0_899976223 = 7373, Fix1_175875602 = 9633, Fix1_501321110 = 12299, Fix1_847759065 = 15137;
        private const int Fix1_961570560 = 16069, Fix2_053119869 = 16819, Fix2_562915447 = 20995, Fix3_072711026 = 25172;

        /// <summary>The block's samples from its dequantised coefficients (natural order), level-shifted and clamped, into <paramref name="plane"/> at <paramref name="offset"/>.</summary>
        private static void Idct(int[] block, byte[] plane, int offset, int stride)
        {
            Span<int> work = stackalloc int[64];
            for (int column = 0; column < 8; column++)
            {
                int c0 = block[column], c1 = block[8 + column], c2 = block[16 + column], c3 = block[24 + column];
                int c4 = block[32 + column], c5 = block[40 + column], c6 = block[48 + column], c7 = block[56 + column];
                if ((c1 | c2 | c3 | c4 | c5 | c6 | c7) == 0)
                {
                    int dc = c0 << Pass1Bits;
                    for (int row = 0; row < 8; row++)
                        work[row * 8 + column] = dc;
                    continue;
                }
                Butterfly(c0, c1, c2, c3, c4, c5, c6, c7, ConstBits - Pass1Bits, work, column, 8);
            }
            const int Shift = ConstBits + Pass1Bits + 3;
            Span<int> output = stackalloc int[8];
            for (int row = 0; row < 8; row++)
            {
                Span<int> w = work.Slice(row * 8, 8);
                int target = offset + row * stride;
                if ((w[1] | w[2] | w[3] | w[4] | w[5] | w[6] | w[7]) == 0)
                {
                    byte value = Clamp(((w[0] + (1 << (Pass1Bits + 2))) >> (Pass1Bits + 3)) + 128);
                    plane.AsSpan(target, 8).Fill(value);
                    continue;
                }
                Butterfly(w[0], w[1], w[2], w[3], w[4], w[5], w[6], w[7], Shift, output, 0, 1);
                for (int i = 0; i < 8; i++)
                    plane[target + i] = Clamp(output[i] + 128);
            }
        }

        /// <summary>One 8-point inverse DCT; outputs scaled down by <paramref name="shift"/> bits, rounded, written at <paramref name="at"/> + i·<paramref name="step"/>.</summary>
        private static void Butterfly(int c0, int c1, int c2, int c3, int c4, int c5, int c6, int c7, int shift, Span<int> output, int at, int step)
        {
            // Even part: the rotation of c2 and c6 by π/8·3, and c0 ± c4.
            int z1 = (c2 + c6) * Fix0_541196100;
            int t2 = z1 - c6 * Fix1_847759065;
            int t3 = z1 + c2 * Fix0_765366865;
            int t0 = (c0 + c4) << ConstBits;
            int t1 = (c0 - c4) << ConstBits;
            int e0 = t0 + t3, e3 = t0 - t3, e1 = t1 + t2, e2 = t1 - t2;

            // Odd part: c7, c5, c3, c1 through the four-input rotation network.
            int s1 = c7 + c1, s2 = c5 + c3, s3 = c7 + c3, s4 = c5 + c1;
            int z5 = (s3 + s4) * Fix1_175875602;
            int o0 = c7 * Fix0_298631336, o1 = c5 * Fix2_053119869, o2 = c3 * Fix3_072711026, o3 = c1 * Fix1_501321110;
            s1 *= -Fix0_899976223;
            s2 *= -Fix2_562915447;
            s3 = s3 * -Fix1_961570560 + z5;
            s4 = s4 * -Fix0_390180644 + z5;
            o0 += s1 + s3;
            o1 += s2 + s4;
            o2 += s2 + s3;
            o3 += s1 + s4;

            int round = 1 << (shift - 1);
            output[at] = (e0 + o3 + round) >> shift;
            output[at + 7 * step] = (e0 - o3 + round) >> shift;
            output[at + step] = (e1 + o2 + round) >> shift;
            output[at + 6 * step] = (e1 - o2 + round) >> shift;
            output[at + 2 * step] = (e2 + o1 + round) >> shift;
            output[at + 5 * step] = (e2 - o1 + round) >> shift;
            output[at + 3 * step] = (e3 + o0 + round) >> shift;
            output[at + 4 * step] = (e3 - o0 + round) >> shift;
        }

        private static byte Clamp(int value) => (byte)Math.Clamp(value, 0, 255);

        /// <summary>A progressive frame's coefficients, dequantised and transformed into the component's plane.</summary>
        private void TransformCoefficients(Component component)
        {
            ushort[] quant = _quant[component.QuantTable];
            ReadOnlySpan<byte> zigZag = ZigZag;
            Span<int> natural = stackalloc int[64];
            for (int k = 0; k < 64; k++)
                natural[zigZag[k]] = quant[k];
            var block = new int[64];
            int stride = component.BlocksPerLine * 8;
            for (int y = 0; y < component.BlocksPerColumn; y++)
            {
                for (int x = 0; x < component.BlocksPerLine; x++)
                {
                    ReadOnlySpan<short> coefficients = component.Coefficients.AsSpan((y * component.BlocksPerLine + x) * 64, 64);
                    for (int i = 0; i < 64; i++)
                        block[i] = coefficients[i] * natural[i];
                    Idct(block, component.Plane, y * 8 * stride + x * 8, stride);
                }
            }
        }

        private enum ColourSpace { Grey, Rgb, YCbCr, Cmyk, Ycck }

        /// <summary>
        /// The colour space the components are in: JFIF's YCbCr, or what Adobe's transform flag says; without either, RGB when
        /// the components are named 'R', 'G', 'B', as libjpeg decides.
        /// </summary>
        private ColourSpace Space() => _components.Length switch
        {
            1 => ColourSpace.Grey,
            3 when _jfif => ColourSpace.YCbCr,
            3 when _adobeTransform >= 0 => _adobeTransform == 0 ? ColourSpace.Rgb : ColourSpace.YCbCr,
            3 => _components[0].Id == 'R' && _components[1].Id == 'G' && _components[2].Id == 'B' ? ColourSpace.Rgb : ColourSpace.YCbCr,
            _ => _adobeTransform == 2 ? ColourSpace.Ycck : ColourSpace.Cmyk,
        };

        // JFIF's YCbCr to RGB (R = Y + 1.402 (Cr − 128), G = Y − 0.344136 (Cb − 128) − 0.714136 (Cr − 128), B = Y + 1.772
        // (Cb − 128)) in 16 fraction bits; R and B rounded, G's two terms summed before its one rounding.
        private const int ScaleBits = 16, Half = 1 << (ScaleBits - 1);
        private static readonly int[] CrToR = Table(1.40200, Half, ScaleBits), CbToB = Table(1.77200, Half, ScaleBits);
        private static readonly int[] CrToG = Table(-0.71414, 0, 0), CbToG = Table(-0.34414, Half, 0);

        /// <summary>By sample: factor · (sample − 128) in fixed point, plus <paramref name="add"/>, shifted down by <paramref name="shift"/>.</summary>
        private static int[] Table(double factor, int add, int shift)
        {
            int fix = (int)(Math.Abs(factor) * (1 << ScaleBits) + 0.5) * Math.Sign(factor);
            var table = new int[256];
            for (int i = 0; i < 256; i++)
                table[i] = (fix * (i - 128) + add) >> shift;
            return table;
        }

        private byte[] Output()
        {
            var rgba = new byte[_width * _height * 4];
            int count = _components.Length;
            var rows = new byte[count][];
            for (int c = 0; c < count; c++)
                rows[c] = new byte[_mcusPerLine * _hMax * 8 + 2];
            var columnSums = new int[_mcusPerLine * _hMax * 8 + 2];
            ColourSpace space = Space();
            for (int y = 0; y < Visible(); y++)
            {
                for (int c = 0; c < count; c++)
                    Upsample(_components[c], y, rows[c], columnSums);
                Span<byte> target = rgba.AsSpan(y * _width * 4, _width * 4);
                switch (space)
                {
                    case ColourSpace.Grey:
                    {
                        byte[] grey = rows[0];
                        for (int x = 0; x < _width; x++)
                        {
                            byte v = grey[x];
                            (target[x * 4], target[x * 4 + 1], target[x * 4 + 2], target[x * 4 + 3]) = (v, v, v, 255);
                        }
                        break;
                    }
                    case ColourSpace.Rgb:
                        for (int x = 0; x < _width; x++)
                            (target[x * 4], target[x * 4 + 1], target[x * 4 + 2], target[x * 4 + 3]) = (rows[0][x], rows[1][x], rows[2][x], 255);
                        break;
                    case ColourSpace.YCbCr:
                        YCbCrRow(rows[0], rows[1], rows[2], target);
                        break;
                    default:
                    {
                        // Adobe's CMYK is stored inverted (255 is no ink); Chromium takes R = C·K / 255, likewise G and B, ignoring
                        // any profile. YCCK is that CMYK with C, M, Y as the inverse of an RGB in YCbCr.
                        if (space == ColourSpace.Ycck)
                        {
                            YCbCrRow(rows[0], rows[1], rows[2], target);
                            for (int x = 0; x < _width; x++)
                            {
                                int k = rows[3][x];
                                for (int i = 0; i < 3; i++)
                                    target[x * 4 + i] = (byte)((255 - target[x * 4 + i]) * k / 255);
                            }
                            break;
                        }
                        for (int x = 0; x < _width; x++)
                        {
                            int k = rows[3][x];
                            (target[x * 4], target[x * 4 + 1], target[x * 4 + 2], target[x * 4 + 3]) =
                                ((byte)(rows[0][x] * k / 255), (byte)(rows[1][x] * k / 255), (byte)(rows[2][x] * k / 255), 255);
                        }
                        break;
                    }
                }
            }
            return rgba;
        }

        /// <summary>
        /// The rows shown: all of them, or for a sequential frame cut short those of its whole MCU rows, less the last row
        /// group (<see cref="_vMax"/> rows) when vertical upsampling needs the next MCU row's samples, as libjpeg holds them back
        /// and Chromium shows what libjpeg gave it. The rest stay transparent.
        /// </summary>
        private int Visible()
        {
            if (_mcuRowsDecoded < 0 || _mcuRowsDecoded >= _mcusPerColumn)
                return _height;
            bool context = false;
            foreach (Component component in _components)
                context |= _vMax / component.V == 2 && (_hMax / component.H == 1 || component.Width > 2);
            return Math.Clamp(_mcuRowsDecoded * 8 * _vMax - (context ? _vMax : 0), 0, _height);
        }

        private void YCbCrRow(byte[] luma, byte[] blue, byte[] red, Span<byte> target)
        {
            int[] crToR = CrToR, cbToB = CbToB, crToG = CrToG, cbToG = CbToG;
            for (int x = 0; x < _width; x++)
            {
                int yy = luma[x], cb = blue[x], cr = red[x];
                target[x * 4] = Clamp(yy + crToR[cr]);
                target[x * 4 + 1] = Clamp(yy + ((cbToG[cb] + crToG[cr]) >> ScaleBits));
                target[x * 4 + 2] = Clamp(yy + cbToB[cb]);
                target[x * 4 + 3] = 255;
            }
        }

        /// <summary>
        /// Output row <paramref name="y"/> of a component at the frame's full resolution. 2:1 horizontally, vertically or both
        /// is interpolated with a triangle filter, ¾ of the nearer sample and ¼ of the farther (each sample sits midway between
        /// the two outputs it covers), the edges replicated, the ±½ rounding alternated between output pairs; that is
        /// libjpeg's "fancy" upsampling, which Chromium uses. Other integral ratios replicate samples (and so does 2:1 on a
        /// component under 3 samples wide, as libjpeg does).
        /// </summary>
        private void Upsample(Component component, int y, byte[] row, int[] sums)
        {
            int hs = _hMax / component.H, vs = _vMax / component.V;
            int stride = component.BlocksPerLine * 8, width = component.Width;
            byte[] plane = component.Plane;
            int sourceRow = y / vs;
            bool fancy = width > 2;
            if (hs == 1 && vs == 1)
            {
                plane.AsSpan(sourceRow * stride, width).CopyTo(row);
                return;
            }
            if (hs == 2 && vs == 1 && fancy)
            {
                ReadOnlySpan<byte> input = plane.AsSpan(sourceRow * stride, width);
                row[0] = input[0];
                row[1] = (byte)((input[0] * 3 + input[1] + 2) >> 2);
                for (int i = 1; i < width - 1; i++)
                {
                    int near = input[i] * 3;
                    row[2 * i] = (byte)((near + input[i - 1] + 1) >> 2);
                    row[2 * i + 1] = (byte)((near + input[i + 1] + 2) >> 2);
                }
                row[2 * width - 2] = (byte)((input[width - 1] * 3 + input[width - 2] + 1) >> 2);
                row[2 * width - 1] = input[width - 1];
                return;
            }
            if (vs == 2 && (hs == 1 || (hs == 2 && fancy)))
            {
                // The row nearer this output and the one on its other side, replicated at the component's edges.
                bool upper = (y & 1) == 0;
                int farRow = Math.Clamp(upper ? sourceRow - 1 : sourceRow + 1, 0, component.Height - 1);
                ReadOnlySpan<byte> near = plane.AsSpan(sourceRow * stride, width), far = plane.AsSpan(farRow * stride, width);
                if (hs == 1)
                {
                    int bias = upper ? 1 : 2;
                    for (int i = 0; i < width; i++)
                        row[i] = (byte)((near[i] * 3 + far[i] + bias) >> 2);
                    return;
                }
                for (int i = 0; i < width; i++)
                    sums[i] = near[i] * 3 + far[i];
                row[0] = (byte)((sums[0] * 4 + 8) >> 4);
                row[1] = (byte)((sums[0] * 3 + sums[1] + 7) >> 4);
                for (int i = 1; i < width - 1; i++)
                {
                    int s = sums[i] * 3;
                    row[2 * i] = (byte)((s + sums[i - 1] + 8) >> 4);
                    row[2 * i + 1] = (byte)((s + sums[i + 1] + 7) >> 4);
                }
                row[2 * width - 2] = (byte)((sums[width - 1] * 3 + sums[width - 2] + 8) >> 4);
                row[2 * width - 1] = (byte)((sums[width - 1] * 4 + 7) >> 4);
                return;
            }
            ReadOnlySpan<byte> source = plane.AsSpan(sourceRow * stride, stride);
            for (int x = 0; x < _width; x++)
                row[x] = source[x / hs];
        }
    }
}
