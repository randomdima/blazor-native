using System;
using System.IO;

namespace BlazorNative.Images
{
    public sealed partial class JpegDecoder
    {
        /// <summary>A Huffman table (T.81 Annex C, F.2.2.3): a 9-bit lookup for short codes, the canonical limits for the rest.</summary>
        private sealed class HuffmanTable
        {
            public const int LookupBits = 9;
            /// <summary>By the next 9 bits: the code's length « 8 | its symbol; 0 when the code is longer.</summary>
            public readonly ushort[] Lookup = new ushort[1 << LookupBits];
            /// <summary>By length: the largest code of that length + 1, as a 16-bit left-aligned value; past every code for unused lengths.</summary>
            public readonly int[] Limit = new int[18];
            /// <summary>By length: the index in <see cref="Symbols"/> of the first code of that length, less that code.</summary>
            public readonly int[] Offset = new int[17];
            public readonly byte[] Symbols;

            public HuffmanTable(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> symbols)
            {
                Symbols = symbols.ToArray();
                int code = 0, index = 0;
                for (int length = 1; length <= 16; length++)
                {
                    int count = counts[length - 1];
                    Offset[length] = index - code;
                    for (int i = 0; i < count; i++, code++, index++)
                    {
                        if (length <= LookupBits)
                        {
                            int first = code << (LookupBits - length);
                            Lookup.AsSpan(first, 1 << (LookupBits - length)).Fill((ushort)(length << 8 | symbols[index]));
                        }
                    }
                    if (code > 1 << length)
                        throw new InvalidDataException("a JPEG Huffman table with more codes than its lengths allow");
                    Limit[length] = code << (16 - length);
                    code <<= 1;
                }
                Limit[17] = int.MaxValue;
            }
        }

        // The entropy-coded segment's bits: up to 64 in a word, most significant first. Stuffed zero bytes after 0xFF are
        // dropped; at a marker or the end of the data, zero bits are fed (T.81 F.2.2.5's reader would stop), and
        // _insufficient set once the scan reads past them, as libjpeg leaves the rest of such a scan undecoded.
        private ulong _bits;
        private int _bitCount;
        private bool _atMarker;
        private int _zeroBytes;
        private bool _insufficient;
        private int _eobRun;

        private void ResetBits()
        {
            (_bits, _bitCount, _zeroBytes) = (0, 0, 0);
        }

        private void Fill()
        {
            while (_bitCount <= 56)
            {
                int b = 0;
                if (!_atMarker && _at < _data.Length)
                {
                    b = _data[_at];
                    if (b == 0xFF)
                    {
                        int next = _at + 1 < _data.Length ? _data[_at + 1] : -1;
                        if (next == 0)
                            _at += 2;
                        else if (next == 0xFF)
                        {
                            _at++;
                            continue;
                        }
                        else
                        {
                            _atMarker = true;
                            b = 0;
                            _zeroBytes++;
                        }
                    }
                    else
                        _at++;
                }
                else
                    _zeroBytes++;
                _bits |= (ulong)b << (56 - _bitCount);
                _bitCount += 8;
            }
        }

        private int Bits(int count)
        {
            if (count == 0)
                return 0;
            if (_bitCount < count)
                Fill();
            int value = (int)(_bits >> (64 - count));
            _bits <<= count;
            _bitCount -= count;
            return value;
        }

        private int Bit()
        {
            if (_bitCount < 1)
                Fill();
            int value = (int)(_bits >> 63);
            _bits <<= 1;
            _bitCount--;
            return value;
        }

        /// <summary>T.81 F.2.2.1 EXTEND: <paramref name="count"/> bits as a signed magnitude.</summary>
        private int Receive(int count)
        {
            int value = Bits(count);
            return value < 1 << (count - 1) ? value - (1 << count) + 1 : value;
        }

        private int DecodeSymbol(HuffmanTable table)
        {
            if (_bitCount < 16)
                Fill();
            int entry = table.Lookup[(int)(_bits >> (64 - HuffmanTable.LookupBits))];
            if (entry != 0)
            {
                int length = entry >> 8;
                _bits <<= length;
                _bitCount -= length;
                return entry & 0xFF;
            }
            int peek = (int)(_bits >> 48);
            int size = HuffmanTable.LookupBits + 1;
            while (peek >= table.Limit[size])
                size++;
            if (size > 16)
            {
                // No code of 16 bits or fewer: corrupt data. Treated as the end of the data.
                _insufficient = true;
                return 0;
            }
            _bits <<= size;
            _bitCount -= size;
            int index = table.Offset[size] + (peek >> (16 - size));
            return (uint)index < (uint)table.Symbols.Length ? table.Symbols[index] : 0;
        }

        /// <summary>Whether a made-up zero bit has been read: the scan's data is gone.</summary>
        private bool Exhausted => _insufficient || _bitCount < _zeroBytes * 8;

        private void Scan(ReadOnlySpan<byte> header)
        {
            if (header.Length < 1)
                throw new InvalidDataException("a short JPEG scan header");
            int count = header[0];
            if (count is < 1 or > 4 || header.Length < 4 + 2 * count)
                throw new InvalidDataException("a malformed JPEG scan header");
            var components = new Component[count];
            for (int i = 0; i < count; i++)
            {
                int id = header[1 + 2 * i], tables = header[2 + 2 * i];
                Component component = Array.Find(_components, c => c.Id == id) ?? throw new InvalidDataException($"a JPEG scan of component {id}, not in its frame");
                (component.DcTable, component.AcTable) = (tables >> 4, tables & 15);
                if (component.DcTable > 3 || component.AcTable > 3)
                    throw new InvalidDataException("a JPEG scan's table out of range");
                components[i] = component;
            }
            int at = 1 + 2 * count;
            int start = header[at], end = header[at + 1], high = header[at + 2] >> 4, low = header[at + 2] & 15;
            if (!_progressive)
                (start, end, high, low) = (0, 63, 0, 0);
            else if (start > end || end > 63 || (start == 0 && end != 0) || (start > 0 && count != 1) || low > 13)
                throw new InvalidDataException("a progressive JPEG scan's spectral selection or approximation out of range");
            foreach (Component component in components)
            {
                if (start == 0 && high == 0 && _dcTables[component.DcTable] == null || end > 0 && _acTables[component.AcTable] == null)
                    throw new InvalidDataException("a JPEG scan without its Huffman table");
                if (_quant[component.QuantTable] == null)
                    throw new InvalidDataException("a JPEG scan without its quantisation table");
                component.DcPredictor = 0;
            }
            ResetBits();
            (_atMarker, _eobRun, _insufficient) = (false, 0, false);
            var block = new int[64];
            // Non-interleaved: the component's blocks in raster order, the MCU one block (A.2.2).
            bool interleaved = count > 1;
            int perLine = interleaved ? _mcusPerLine : components[0].RealBlocksPerLine;
            int total = interleaved ? _mcusPerLine * _mcusPerColumn : perLine * components[0].RealBlocksPerColumn;
            int n = 0;
            for (; n < total; n++)
            {
                if (Restart(n, components))
                    break;
                int x = n % perLine, y = n / perLine;
                if (!interleaved)
                {
                    DecodeBlock(components[0], x, y, start, end, high, low, block);
                    continue;
                }
                foreach (Component component in components)
                {
                    for (int v = 0; v < component.V; v++)
                        for (int h = 0; h < component.H; h++)
                            DecodeBlock(component, x * component.H + h, y * component.V + v, start, end, high, low, block);
                }
            }
            // An MCU that read past the data is as good as not decoded; Chromium shows a sequential image's rows up to the last
            // whole MCU row (Visible), a progressive one whole.
            int decoded = Exhausted ? n - 1 : n;
            if (!_progressive && count == _components.Length && decoded < total)
                _mcuRowsDecoded = Math.Max(0, decoded) / perLine;
        }

        /// <summary>
        /// Before MCU <paramref name="n"/>: at a restart interval's end, the bits left are dropped, the RST marker passed and the
        /// predictors reset (F.2.1.3.1, G.1.2.2's EOBRUN too). True once the data is gone: the scan stops, its remaining blocks undecoded.
        /// </summary>
        private bool Restart(int n, Component[] components)
        {
            if (_restartInterval > 0 && n > 0 && n % _restartInterval == 0)
            {
                // Past what the reader took, the marker should follow; resynchronise on the next RST otherwise.
                while (_at + 1 < _data.Length && !(_data[_at] == 0xFF && _data[_at + 1] is >= 0xD0 and <= 0xD7))
                {
                    if (_data[_at] == 0xFF && _data[_at + 1] is not 0x00 and not 0xFF)
                        return true;
                    _at++;
                }
                if (_at + 1 >= _data.Length)
                    return true;
                _at += 2;
                ResetBits();
                (_atMarker, _eobRun) = (false, 0);
                foreach (Component component in components)
                    component.DcPredictor = 0;
                return false;
            }
            return Exhausted;
        }

        private void DecodeBlock(Component component, int x, int y, int start, int end, int high, int low, int[] block)
        {
            if (!_progressive)
            {
                block.AsSpan().Clear();
                DecodeSequential(component, block);
                Idct(block, component.Plane, (y * 8 * component.BlocksPerLine + x) * 8, component.BlocksPerLine * 8);
                return;
            }
            Span<short> coefficients = component.Coefficients.AsSpan((y * component.BlocksPerLine + x) * 64, 64);
            if (start == 0)
            {
                if (high == 0)
                {
                    int t = DecodeSymbol(_dcTables[component.DcTable]);
                    component.DcPredictor += t == 0 ? 0 : Receive(t);
                    coefficients[0] = (short)(component.DcPredictor << low);
                }
                else if (Bit() != 0)
                    coefficients[0] |= (short)(1 << low);
            }
            else if (high == 0)
                DecodeAcFirst(component, coefficients, start, end, low);
            else
                DecodeAcRefine(component, coefficients, start, end, low);
        }

        /// <summary>A sequential block (F.2.2): DC difference and AC run-lengths, dequantised into natural order.</summary>
        private void DecodeSequential(Component component, int[] block)
        {
            ushort[] quant = _quant[component.QuantTable];
            int t = DecodeSymbol(_dcTables[component.DcTable]);
            component.DcPredictor += t == 0 ? 0 : Receive(t);
            block[0] = component.DcPredictor * quant[0];
            HuffmanTable ac = _acTables[component.AcTable];
            ReadOnlySpan<byte> zigZag = ZigZag;
            for (int k = 1; k < 64; k++)
            {
                int rs = DecodeSymbol(ac);
                int run = rs >> 4, size = rs & 15;
                if (size == 0)
                {
                    if (run != 15)
                        break;
                    k += 15;
                    continue;
                }
                k += run;
                if (k > 63)
                    break;
                block[zigZag[k]] = Receive(size) * quant[k];
            }
        }

        /// <summary>G.1.2.2: a spectral band's first approximation, with end-of-band runs over blocks.</summary>
        private void DecodeAcFirst(Component component, Span<short> coefficients, int start, int end, int low)
        {
            if (_eobRun > 0)
            {
                _eobRun--;
                return;
            }
            HuffmanTable ac = _acTables[component.AcTable];
            ReadOnlySpan<byte> zigZag = ZigZag;
            for (int k = start; k <= end; k++)
            {
                int rs = DecodeSymbol(ac);
                int run = rs >> 4, size = rs & 15;
                if (size == 0)
                {
                    if (run < 15)
                    {
                        _eobRun = (1 << run) - 1 + Bits(run);
                        break;
                    }
                    k += 15;
                    continue;
                }
                k += run;
                coefficients[zigZag[k]] = (short)(Receive(size) * (1 << low));
            }
        }

        /// <summary>
        /// G.1.2.3: a spectral band's next bit. Coefficients already non-zero take a correction bit each; a new one (±1 at this
        /// bit) lands after the run of zero-history coefficients its symbol names, corrections read along the way.
        /// </summary>
        private void DecodeAcRefine(Component component, Span<short> coefficients, int start, int end, int low)
        {
            int plus = 1 << low, minus = -1 << low;
            ReadOnlySpan<byte> zigZag = ZigZag;
            int k = start;
            if (_eobRun == 0)
            {
                HuffmanTable ac = _acTables[component.AcTable];
                for (; k <= end; k++)
                {
                    int rs = DecodeSymbol(ac);
                    int run = rs >> 4, size = rs & 15, value = 0;
                    if (size != 0)
                        value = Bit() != 0 ? plus : minus;
                    else if (run != 15)
                    {
                        _eobRun = (1 << run) + Bits(run);
                        break;
                    }
                    while (k <= end)
                    {
                        int at = zigZag[k];
                        if (coefficients[at] != 0)
                            Correct(coefficients, at, plus, minus);
                        else if (--run < 0)
                            break;
                        k++;
                    }
                    if (value != 0 && k <= 63)
                        coefficients[zigZag[k]] = (short)value;
                }
            }
            if (_eobRun > 0)
            {
                for (; k <= end; k++)
                {
                    int at = zigZag[k];
                    if (coefficients[at] != 0)
                        Correct(coefficients, at, plus, minus);
                }
                _eobRun--;
            }
        }

        private void Correct(Span<short> coefficients, int at, int plus, int minus)
        {
            if (Bit() != 0 && (coefficients[at] & plus) == 0)
                coefficients[at] += (short)(coefficients[at] >= 0 ? plus : minus);
        }
    }
}
