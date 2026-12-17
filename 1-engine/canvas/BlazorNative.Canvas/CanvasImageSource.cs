using System;
using System.Runtime.CompilerServices;
using BlazorNative.Images;

namespace BlazorNative.Canvas
{
    /// <summary>
    /// Pixels a canvas draws from (HTML §4.12.5.1.14's <c>CanvasImageSource</c>): a decoded image or another canvas's
    /// bitmap, as premultiplied RGBA.
    /// </summary>
    public sealed class CanvasImageSource
    {
        private static readonly ConditionalWeakTable<DecodedImage, CanvasImageSource> Decoded = new ConditionalWeakTable<DecodedImage, CanvasImageSource>();

        private readonly byte[] _pixels;

        private CanvasImageSource(byte[] premultiplied, int width, int height) => (_pixels, Width, Height) = (premultiplied, width, height);

        public int Width { get; }
        public int Height { get; }

        /// <summary>
        /// A decoded image (an <c>img</c>'s, PNG or SVG) as a source, premultiplied once and kept with the image; a vector
        /// image is rasterised at its natural size. Null for an image with no pixels.
        /// </summary>
        public static CanvasImageSource From(DecodedImage image)
        {
            if (image == null)
                return null;
            CanvasImageSource source = Decoded.GetValue(image, static image =>
            {
                DecodedImage raster = image.Vector is { } vector && image.Width > 0 && image.Height > 0
                    ? new SvgRasterizer().Rasterize(vector, image.Width, image.Height)
                    : image;
                if (raster.Width <= 0 || raster.Height <= 0 || raster.Rgba.Length < raster.Width * raster.Height * 4)
                    return new CanvasImageSource([], 0, 0);
                var premultiplied = new byte[raster.Width * raster.Height * 4];
                CanvasBitmap.Premultiply(raster.Rgba, premultiplied);
                return new CanvasImageSource(premultiplied, raster.Width, raster.Height);
            });
            return source.Width > 0 ? source : null;
        }

        /// <summary>A canvas's bitmap as a source: its pixels as they are now, copied, so drawing it into itself reads what was there.</summary>
        public static CanvasImageSource From(CanvasBitmap bitmap)
            => bitmap == null || bitmap.Width == 0 || bitmap.Height == 0 ? null : new CanvasImageSource(bitmap.Pixels.ToArray(), bitmap.Width, bitmap.Height);

        /// <summary>
        /// The premultiplied colour at (<paramref name="u"/>, <paramref name="v"/>) in source pixels: bilinear between texel
        /// centres when <paramref name="smooth"/>, else the nearest texel; each axis wrapped, or clamped to texels
        /// [left, right) × [top, bottom).
        /// </summary>
        internal void Sample(float u, float v, bool smooth, bool wrapX, bool wrapY, int left, int top, int right, int bottom, Span<float> rgba)
        {
            if (!smooth)
            {
                int i = Texel(X((int)MathF.Floor(u), wrapX, left, right), Y((int)MathF.Floor(v), wrapY, top, bottom));
                (rgba[0], rgba[1], rgba[2], rgba[3]) = (_pixels[i] / 255f, _pixels[i + 1] / 255f, _pixels[i + 2] / 255f, _pixels[i + 3] / 255f);
                return;
            }
            float fx = u - 0.5f, fy = v - 0.5f;
            int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
            float tx = fx - x0, ty = fy - y0;
            int ax = X(x0, wrapX, left, right), bx = X(x0 + 1, wrapX, left, right);
            int ay = Y(y0, wrapY, top, bottom), by = Y(y0 + 1, wrapY, top, bottom);
            int p00 = Texel(ax, ay), p10 = Texel(bx, ay), p01 = Texel(ax, by), p11 = Texel(bx, by);
            float w00 = (1 - tx) * (1 - ty), w10 = tx * (1 - ty), w01 = (1 - tx) * ty, w11 = tx * ty;
            for (int c = 0; c < 4; c++)
                rgba[c] = (_pixels[p00 + c] * w00 + _pixels[p10 + c] * w10 + _pixels[p01 + c] * w01 + _pixels[p11 + c] * w11) / 255f;
        }

        /// <inheritdoc cref="Sample(float, float, bool, bool, bool, int, int, int, int, Span{float})"/>
        internal void Sample(float u, float v, bool smooth, bool wrapX, bool wrapY, Span<float> rgba)
            => Sample(u, v, smooth, wrapX, wrapY, 0, 0, Width, Height, rgba);

        private int Texel(int x, int y) => (y * Width + x) * 4;

        private int X(int x, bool wrap, int left, int right) => wrap ? Wrap(x, Width) : Math.Clamp(x, left, right - 1);

        private int Y(int y, bool wrap, int top, int bottom) => wrap ? Wrap(y, Height) : Math.Clamp(y, top, bottom - 1);

        private static int Wrap(int i, int n)
        {
            int m = i % n;
            return m < 0 ? m + n : m;
        }
    }
}
