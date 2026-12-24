using System.Buffers.Binary;
using BlazorNative.Images;

namespace BlazorNative.Tests;

/// <summary>
/// The JPEG, WebP and GIF decoders (Tech-Debt E44) against Chromium's decodes of the test images, the JPEG, WebP and GIF files of
/// 1-engine/common/tests/reference/pages: each case's pixels as headless Chromium drew them into a canvas, in
/// 1-engine/common/tests/decodes, written by 1-engine/common/tests/harness/image-oracle.cs. Malformed and cut-short files fail as <see cref="InvalidDataException"/>,
/// the one exception an image load reports and survives, where Chromium shows a broken image.
/// </summary>
public class ImageDecoderTests
{
    private static string Case(string name) => Repository.ReferencePages(name);

    public static TheoryData<string> Cases => [.. Directory.GetFiles(Repository.ReferencePages())
        .Where(f => Path.GetExtension(f) is ".jpg" or ".webp" or ".gif").Select(Path.GetFileName).Order(StringComparer.Ordinal)];

    /// <summary>
    /// Opaque pixels exactly; elsewhere alpha exactly and colour within 1 of Chromium's once premultiplied, as its canvas
    /// keeps them premultiplied and getImageData divides them out again.
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void DecodesAsChromiumDoes(string name)
    {
        DecodedImage image = ImageStore.Decode(File.ReadAllBytes(Case(name)));
        DecodedImage chromium = PngDecoder.Decode(File.ReadAllBytes(Repository.Path("1-engine/common/tests/decodes", name + ".png")));
        Assert.Equal((chromium.Width, chromium.Height), (image.Width, image.Height));
        byte[] expected = chromium.Rgba, actual = image.Rgba;
        for (int i = 0; i < expected.Length; i += 4)
        {
            int alpha = expected[i + 3];
            Assert.True(actual[i + 3] == alpha, $"{name}: alpha {actual[i + 3]} at pixel {i / 4}, Chromium's {alpha}");
            for (int c = 0; c < 3; c++)
            {
                int e = expected[i + c], a = actual[i + c], tolerance = 0;
                if (alpha < 255)
                    (e, a, tolerance) = ((e * alpha + 127) / 255, (a * alpha + 127) / 255, 1);
                Assert.True(Math.Abs(e - a) <= tolerance, $"{name}: channel {c} {actual[i + c]} at pixel {i / 4}, Chromium's {expected[i + c]}");
            }
        }
    }

    /// <summary>An image not decoded yet is laid out at the size its headers give (Memory-Plan.md ME15): the size it decodes to.</summary>
    [Fact]
    public void HeadersGiveTheDecodedSize()
    {
        int read = 0;
        foreach (string file in Directory.GetFiles(Repository.ReferencePages()).Where(f => Path.GetExtension(f) is ".jpg" or ".webp" or ".gif" or ".png"))
        {
            byte[] bytes = File.ReadAllBytes(file);
            if (!ImageHeader.TryRead(bytes, out int width, out int height))
            {
                Assert.True(width == 0 || Path.GetFileName(file).StartsWith("truncated", StringComparison.Ordinal), file);
                continue;
            }
            DecodedImage image = ImageStore.Decode(bytes);
            Assert.True((image.Width, image.Height) == (width, height), $"{Path.GetFileName(file)}: {width}x{height} in its headers, {image.Width}x{image.Height} decoded");
            read++;
        }
        Assert.True(read >= 30, $"{read} files' headers read");
    }

    /// <summary>A progressive file cut short shows its scans so far over the whole image (Chromium smooths blocks whose bits are missing: Tech-Debt E48).</summary>
    [Fact]
    public void AProgressiveJpegCutShortDecodesWhole()
    {
        byte[] file = File.ReadAllBytes(Case("progressive-420.jpg"));
        DecodedImage image = ImageStore.Decode(file[..(file.Length / 2)]);
        Assert.Equal((97, 67), (image.Width, image.Height));
        Assert.All(Enumerable.Range(0, 97 * 67), i => Assert.Equal(255, image.Rgba[i * 4 + 3]));
    }

    /// <summary>
    /// A WebP shorter than its RIFF or chunk sizes say fails, as libwebp fails it; one cut short with its sizes rewritten
    /// shows the rows decoded (the truncated-*.webp cases), and so does Chromium.
    /// </summary>
    [Theory]
    [InlineData("lossy.webp")]
    [InlineData("lossless.webp")]
    [InlineData("lossy-alpha.webp")]
    [InlineData("lossy-alpha-raw.webp")]
    public void AWebPShorterThanItsSizesIsInvalidData(string name)
    {
        byte[] file = File.ReadAllBytes(Case(name));
        Assert.Throws<InvalidDataException>(() => ImageStore.Decode(file[..(file.Length * 3 / 4)]));
    }

    /// <summary>A VP8 frame whose first partition (the modes) is cut short fails, as libwebp's decoder needs it whole.</summary>
    [Fact]
    public void AWebPCutInItsFirstPartitionIsInvalidData()
    {
        byte[] file = File.ReadAllBytes(Case("lossy.webp"));
        int length = 20 + 10 + 20;
        byte[] cut = file[..length];
        BinaryPrimitives.WriteUInt32LittleEndian(cut.AsSpan(4), (uint)(length - 8));
        BinaryPrimitives.WriteUInt32LittleEndian(cut.AsSpan(16), (uint)(length - 20));
        Assert.Throws<InvalidDataException>(() => ImageStore.Decode(cut));
    }

    /// <summary>SOF markers of frames the decoder does not read: arithmetic coding (C9), lossless (C3), 12-bit samples.</summary>
    [Theory]
    [InlineData(0xC9, 8)]
    [InlineData(0xC3, 8)]
    [InlineData(0xC0, 12)]
    public void UnreadJpegFramesAreInvalidData(int marker, int precision)
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, (byte)marker, 0, 11, (byte)precision, 0, 8, 0, 8, 1, 1, 0x11, 0, 0xFF, 0xD9];
        Assert.Throws<InvalidDataException>(() => ImageStore.Decode(jpeg));
    }

    /// <summary>A size past 2²⁶ pixels (the PNG decoder's bound) fails before anything is allocated for it.</summary>
    [Fact]
    public void AHugeJpegIsInvalidData()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xC0, 0, 11, 8, 0xFF, 0xFF, 0xFF, 0xFF, 1, 1, 0x11, 0, 0xFF, 0xD9];
        Assert.Throws<InvalidDataException>(() => ImageStore.Decode(jpeg));
    }

    [Fact]
    public void GarbageAfterTheSignaturesIsInvalidData()
    {
        var random = new Random(7);
        foreach (string name in (string[])["baseline-420.jpg", "progressive-420.jpg", "lossy.webp", "lossless.webp", "lossy-alpha.webp"])
        {
            byte[] file = File.ReadAllBytes(Case(name));
            for (int round = 0; round < 20; round++)
            {
                byte[] damaged = (byte[])file.Clone();
                for (int k = 0; k < 8; k++)
                    damaged[random.Next(32, damaged.Length)] = (byte)random.Next(256);
                try
                {
                    ImageStore.Decode(damaged);
                }
                catch (InvalidDataException)
                {
                }
            }
        }
    }

    /// <summary>A WebP chunk whose size runs past the file fails, as libwebp fails it.</summary>
    [Fact]
    public void AWebPChunkLongerThanTheFileIsInvalidData()
    {
        byte[] file = File.ReadAllBytes(Case("lossy.webp"));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(16), 1u << 30);
        Assert.Throws<InvalidDataException>(() => ImageStore.Decode(file));
    }
}
