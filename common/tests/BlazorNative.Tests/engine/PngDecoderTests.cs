using System.Buffers.Binary;
using System.IO.Compression;
using BlazorNative.Images;

namespace BlazorNative.Tests;

/// <summary>Malformed PNGs fail as <see cref="InvalidDataException"/>, the one exception an image load reports and survives (<see cref="ImageStore"/>).</summary>
public class PngDecoderTests
{
    [Fact]
    public void AShortHeaderIsInvalidData()
    {
        byte[] png = Png(Chunk("IHDR", [0, 0, 0, 1, 0]), Chunk("IEND", []));
        Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(png));
    }

    /// <summary>A 16-bit RGBA row of 40,000,000 pixels is 320,000,000 bytes, past an int's range: its data is short, not an overflow.</summary>
    [Fact]
    public void AWideSixteenBitImageIsInvalidData()
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, 40_000_000);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), 1);
        (header[8], header[9]) = (16, 6);
        var data = new MemoryStream();
        using (var deflate = new ZLibStream(data, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(new byte[64]);
        byte[] png = Png(Chunk("IHDR", header), Chunk("IDAT", data.ToArray()), Chunk("IEND", []));
        Assert.Throws<InvalidDataException>(() => PngDecoder.Decode(png));
    }

    private static byte[] Png(params byte[][] chunks) => [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, .. chunks.SelectMany(c => c)];

    /// <summary>A chunk with a CRC of 0: the decoder does not check it.</summary>
    private static byte[] Chunk(string type, byte[] body)
    {
        var chunk = new byte[12 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, body.Length);
        System.Text.Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
        body.CopyTo(chunk, 8);
        return chunk;
    }
}
