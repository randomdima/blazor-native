using System.Buffers.Binary;
using BlazorNative.Text;

namespace BlazorNative.Tests;

/// <summary>
/// Fonts the reader must refuse without throwing (FontSet reports and skips them), and pair kerning's rules on value
/// records that the vendored fonts never exercise, on a GPOS table built here.
/// </summary>
public class FontRobustnessTests
{
    /// <summary>The vendored regular face with <paramref name="tag"/>'s table cut to <paramref name="length"/> bytes, its checksum made to match.</summary>
    private static byte[] WithShortTable(string tag, int length)
    {
        byte[] data = File.ReadAllBytes(Repository.Fonts("LiberationSans-Regular.ttf"));
        int count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
        for (int i = 0; i < count; i++)
        {
            Span<byte> record = data.AsSpan(12 + i * 16, 16);
            if (BinaryPrimitives.ReadUInt32BigEndian(record) != FontTable.TagOf(tag))
                continue;
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]);
            BinaryPrimitives.WriteUInt32BigEndian(record[12..], (uint)length);
            BinaryPrimitives.WriteUInt32BigEndian(record[4..], Checksum(data.AsSpan(offset, length), tag == "head"));
            return data;
        }
        throw new InvalidOperationException("no " + tag);
    }

    private static uint Checksum(ReadOnlySpan<byte> table, bool head)
    {
        uint sum = 0;
        for (int i = 0; i < table.Length; i += 4)
        {
            if (head && i == 8)
                continue;
            uint word = 0;
            for (int b = 0; b < 4; b++)
                word = word << 8 | (i + b < table.Length ? table[i + b] : 0u);
            sum += word;
        }
        return sum;
    }

    [Theory]
    [InlineData("head", 20)]
    [InlineData("hhea", 30)]
    [InlineData("maxp", 4)]
    [InlineData("hmtx", 40)]
    [InlineData("loca", 100)]
    [InlineData("cmap", 2)]
    [InlineData("cmap", 40)]
    [InlineData("name", 10)]
    [InlineData("GPOS", 12)]
    public void AShortTableIsReportedNotThrown(string tag, int length)
    {
        Font font = Font.Load(WithShortTable(tag, length), out string error);
        Assert.Null(font);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Theory]
    [MemberData(nameof(TextPorts.Fonts), MemberType = typeof(TextPorts))]
    public void TheVendoredFontsKernWithoutPlacingGlyphs(string file)
        => Assert.False(Font.Load(File.ReadAllBytes(Repository.Fonts(file)), out _)!.Kerning.Places);

    /// <summary>
    /// A GPOS table with one 'kern' lookup of one pair-adjustment subtable (format 1): glyph 1 then glyph 2 is moved by
    /// <paramref name="advance1"/> and <paramref name="advance2"/>, with the value formats given.
    /// </summary>
    private static byte[] Gpos(int format1, int format2, short advance1, short advance2)
    {
        var bytes = new List<byte>();
        void U16(int value) => bytes.AddRange([(byte)(value >> 8), (byte)value]);
        void Tag(string tag) => bytes.AddRange(tag.Select(c => (byte)c));
        void Value(int format, short advance)
        {
            for (int bit = 1; bit <= 8; bit <<= 1)
            {
                if ((format & bit) != 0)
                    U16(bit == 4 ? advance : 0);
            }
        }
        const int ScriptList = 10, Script = ScriptList + 8, LangSys = Script + 4, FeatureList = LangSys + 8, Feature = FeatureList + 8,
            LookupList = Feature + 6, Lookup = LookupList + 4, PairPos = Lookup + 8, Coverage = PairPos + 12, PairSet = Coverage + 6;
        U16(1); U16(0); U16(ScriptList); U16(FeatureList); U16(LookupList);
        U16(1); Tag("DFLT"); U16(Script - ScriptList);
        U16(LangSys - Script); U16(0);
        U16(0); U16(0xFFFF); U16(1); U16(0);
        U16(1); Tag("kern"); U16(Feature - FeatureList);
        U16(0); U16(1); U16(0);
        U16(1); U16(Lookup - LookupList);
        U16(2); U16(0); U16(1); U16(PairPos - Lookup);
        U16(1); U16(Coverage - PairPos); U16(format1); U16(format2); U16(1); U16(PairSet - PairPos);
        U16(1); U16(1); U16(1);
        U16(1); U16(2); Value(format1, advance1); Value(format2, advance2);
        return bytes.ToArray();
    }

    private static List<ShapedGlyph> Kerned(byte[] gpos, params int[] glyphs)
    {
        var shaped = glyphs.Select((g, i) => new ShapedGlyph(g, i, 100)).ToList();
        Kerning.FromGpos(gpos).Apply(shaped);
        return shaped;
    }

    /// <summary>Glyph 1 is covered but 1, 1 is no pair: the next pair, 1, 2, is still tried, though the subtable uses its second value record.</summary>
    [Fact]
    public void AFailedPairDoesNotSkipTheNext()
    {
        List<ShapedGlyph> glyphs = Kerned(Gpos(4, 4, -10, -20), 1, 1, 2);
        Assert.Equal([100, 90, 80], glyphs.Select(g => g.Advance));
    }

    [Fact]
    public void AMatchedPairWithASecondRecordDoesNotStartTheNext()
    {
        List<ShapedGlyph> glyphs = Kerned(Gpos(4, 4, -10, -20), 1, 2, 2);
        Assert.Equal([90, 80, 100], glyphs.Select(g => g.Advance));
    }

    [Fact]
    public void PlacementsAreKeptAndNoted()
    {
        Assert.False(Kerning.FromGpos(Gpos(4, 0, -10, 0)).Places);
        Assert.True(Kerning.FromGpos(Gpos(5, 0, -10, 0)).Places);
    }
}
