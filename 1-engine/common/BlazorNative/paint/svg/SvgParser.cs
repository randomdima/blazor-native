using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BlazorNative.Css;
using BlazorNative.Paint;

namespace BlazorNative.Images
{
    /// <summary>
    /// Reads an SVG document into an <see cref="SvgDocument"/> (Hosting-Model-Plan.md HM5): a small XML reader (no DTDs,
    /// no entities but XML's own and character references), then the subset's elements with their presentation attributes
    /// and <c>style</c> declarations, inherited as CSS inherits them. Untrusted input: the text, the element count, the depth
    /// and the path data are bounded, and what lies past a bound is skipped and named, not followed.
    /// </summary>
    internal sealed class SvgParser
    {
        public const int MaxBytes = 4 << 20, MaxElements = 100_000, MaxDepth = 64, MaxVerbs = 1 << 20;

        private readonly string _text;
        private int _position;
        private readonly List<(string Name, string Value)> _attributes = new List<(string, string)>();
        private readonly SvgPath _path = new SvgPath();
        private readonly List<SvgShape> _shapes = new List<SvgShape>();
        private readonly List<SvgItem> _items = new List<SvgItem>();
        private readonly List<string> _skipped = new List<string>();
        private int _elements;
        /// <summary>The root viewport's size in user units, for percentages.</summary>
        private float _viewportWidth = 300, _viewportHeight = 150;

        private SvgParser(string text) => _text = text;

        /// <summary>The inherited properties as computed for an element, and its own opacity and display.</summary>
        private struct Style
        {
            public uint Color;
            public Paint Fill, Stroke;
            public float FillOpacity, StrokeOpacity, StrokeWidth, MiterLimit, Opacity;
            public bool EvenOdd, Hidden, DisplayNone;
            public SvgLineCap Cap;
            public SvgLineJoin Join;

            public static Style Initial => new Style
            {
                Color = 0x000000FF, Fill = new Paint(PaintKind.Color, 0x000000FF), Stroke = new Paint(PaintKind.None, 0),
                FillOpacity = 1, StrokeOpacity = 1, StrokeWidth = 1, MiterLimit = 4, Opacity = 1,
            };
        }

        private enum PaintKind : byte { None, Color, CurrentColor }

        /// <summary>A fill or stroke: none, a straight 0xRRGGBBAA colour, or currentColor.</summary>
        private readonly record struct Paint(PaintKind Kind, uint Rgba);

        public static SvgDocument Parse(ReadOnlySpan<byte> data)
        {
            if (data.Length > MaxBytes)
                throw new InvalidDataException($"an SVG of {data.Length} bytes, over the {MaxBytes} the engine reads");
            if (data.StartsWith("\uFEFF"u8))
                data = data[3..];
            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(data);
            }
            catch (DecoderFallbackException)
            {
                throw new InvalidDataException("an SVG that is not UTF-8");
            }
            return new SvgParser(text).Document();
        }

        private SvgDocument Document()
        {
            var document = new SvgDocument { Aspect = SvgAspect.Default, Width = float.NaN, Height = float.NaN };
            Token token = Next(out string name, out bool selfClosing);
            if (token != Token.Start || LocalName(name) != "svg")
                throw new InvalidDataException("not an SVG document: its root is not <svg>");
            _elements = 1;
            document.Width = RootLength(Attribute("width"));
            document.Height = RootLength(Attribute("height"));
            document.ViewBox = ViewBox(Attribute("viewBox"));
            document.Aspect = AspectRatio(Attribute("preserveAspectRatio"));
            if (document.ViewBox is var (_, _, w, h))
                (_viewportWidth, _viewportHeight) = (w, h);
            else if (!float.IsNaN(document.Width) && !float.IsNaN(document.Height))
                (_viewportWidth, _viewportHeight) = (document.Width, document.Height);
            if (Attribute("transform") != null)
                Skip("transform on the root <svg>");
            Style style = Resolve(Style.Initial);
            if (!style.DisplayNone && !selfClosing)
                Group(style, Affine.Identity, name, 0);
            else if (!selfClosing)
                SkipContent(name);
            document.Verbs = _path.Verbs.ToArray();
            document.Points = _path.Points.ToArray();
            document.Shapes = _shapes.ToArray();
            document.Items = _items.ToArray();
            document.Skipped = _skipped.ToArray();
            return document;
        }

        // ---- elements ----

        /// <summary>A container's children up to its end tag, in a layer when its opacity is below 1.</summary>
        private void Group(Style style, Affine transform, string name, int depth)
        {
            float opacity = style.Opacity;
            bool layer = opacity < 1;
            if (layer)
                _items.Add(new SvgItem(SvgItemKind.PushLayer, -1, opacity));
            style.Opacity = 1;
            while (true)
            {
                Token token = Next(out string child, out bool selfClosing);
                if (token == Token.Eof)
                    throw new InvalidDataException($"<{name}> is not closed");
                if (token == Token.End)
                {
                    if (child != name)
                        throw new InvalidDataException($"</{child}> closes <{name}>");
                    break;
                }
                Element(child, selfClosing, style, transform, depth + 1);
            }
            if (layer)
                _items.Add(new SvgItem(SvgItemKind.PopLayer, -1, opacity));
        }

        private void Element(string name, bool selfClosing, Style parent, Affine parentTransform, int depth)
        {
            string local = LocalName(name);
            if (++_elements > MaxElements || depth > MaxDepth)
            {
                Skip(_elements > MaxElements ? $"elements past the {MaxElements}th" : $"elements nested deeper than {MaxDepth}");
                SkipContent(name, selfClosing);
                return;
            }
            switch (local)
            {
                case "g" or "a" or "path" or "rect" or "circle" or "ellipse" or "line" or "polyline" or "polygon":
                    break;
                case null or "title" or "desc" or "metadata" or "defs" or "symbol":
                    SkipContent(name, selfClosing);
                    return;
                default:
                    Skip($"<{local}>");
                    SkipContent(name, selfClosing);
                    return;
            }
            Style style = Resolve(parent);
            Affine transform = parentTransform;
            if (Attribute("transform") is string list)
            {
                if (Transform(list) is Affine own)
                    transform = parentTransform.Then(own);
                else
                    Skip($"transform \"{Shorten(list)}\"");
            }
            if (style.DisplayNone)
            {
                SkipContent(name, selfClosing);
                return;
            }
            if (local is "g" or "a")
            {
                if (!selfClosing)
                    Group(style, transform, name, depth);
                return;
            }
            Shape(local, style, transform);
            SkipContent(name, selfClosing);
        }

        /// <summary>A basic shape or path, as a path in the document's arrays (SVG 1.1 §9, SVG 2 §10.2–10.6), and its paint.</summary>
        private void Shape(string name, Style style, Affine transform)
        {
            int firstVerb = _path.Verbs.Count, firstPoint = _path.Points.Count;
            switch (name)
            {
                case "path":
                    if (!_path.AddPathData(Attribute("d") ?? ""))
                        Skip("path data past an error");
                    break;
                case "rect":
                    _path.AddRect(X(Attribute("x")), Y(Attribute("y")), X(Attribute("width")), Y(Attribute("height")), Auto(Attribute("rx"), true), Auto(Attribute("ry"), false));
                    break;
                case "circle":
                    float r = Diagonal(Attribute("r"));
                    _path.AddEllipse(X(Attribute("cx")), Y(Attribute("cy")), r, r);
                    break;
                case "ellipse":
                    float rx = Auto(Attribute("rx"), true), ry = Auto(Attribute("ry"), false);
                    _path.AddEllipse(X(Attribute("cx")), Y(Attribute("cy")), float.IsNaN(rx) ? ry : rx, float.IsNaN(ry) ? rx : ry);
                    break;
                case "line":
                    _path.Move(X(Attribute("x1")), Y(Attribute("y1")));
                    _path.Line(X(Attribute("x2")), Y(Attribute("y2")));
                    break;
                default:
                    if (!_path.AddPoints(Attribute("points") ?? "", close: name == "polygon"))
                        Skip("points past an error");
                    break;
            }
            if (_path.Verbs.Count > MaxVerbs)
            {
                Skip($"path data past {MaxVerbs} segments");
                _path.Truncate(firstVerb, firstPoint);
                return;
            }
            if (_path.Verbs.Count == firstVerb || style.Hidden)
            {
                _path.Truncate(firstVerb, firstPoint);
                return;
            }
            float fillAlpha = Alpha(style.Fill, style) * style.FillOpacity;
            float strokeAlpha = style.StrokeWidth > 0 ? Alpha(style.Stroke, style) * style.StrokeOpacity : 0;
            // An opacity over a fill or a stroke alone is the same as folding it in; over both it needs a layer.
            bool layer = style.Opacity < 1 && fillAlpha > 0 && strokeAlpha > 0;
            if (!layer)
                (fillAlpha, strokeAlpha) = (fillAlpha * style.Opacity, strokeAlpha * style.Opacity);
            if (fillAlpha <= 0 && strokeAlpha <= 0)
            {
                _path.Truncate(firstVerb, firstPoint);
                return;
            }
            if (layer)
                _items.Add(new SvgItem(SvgItemKind.PushLayer, -1, style.Opacity));
            _items.Add(new SvgItem(SvgItemKind.Shape, _shapes.Count, 1));
            _shapes.Add(new SvgShape
            {
                FirstVerb = firstVerb, VerbCount = _path.Verbs.Count - firstVerb, FirstPoint = firstPoint, Transform = transform,
                FillRgb = Rgb(style.Fill, style), FillAlpha = fillAlpha, StrokeRgb = Rgb(style.Stroke, style), StrokeAlpha = strokeAlpha,
                StrokeWidth = style.StrokeWidth, MiterLimit = style.MiterLimit, EvenOdd = style.EvenOdd, Cap = style.Cap, Join = style.Join,
            });
            if (layer)
                _items.Add(new SvgItem(SvgItemKind.PopLayer, -1, style.Opacity));
        }

        private static uint Rgb(Paint paint, Style style) => (paint.Kind == PaintKind.CurrentColor ? style.Color : paint.Rgba) & 0xFFFFFF00;

        private static float Alpha(Paint paint, Style style) => paint.Kind switch
        {
            PaintKind.None => 0,
            PaintKind.CurrentColor => (style.Color & 0xFF) / 255f,
            _ => (paint.Rgba & 0xFF) / 255f,
        };

        // ---- properties ----

        /// <summary>The element's computed properties: the parent's inherited ones, then its presentation attributes, then its style attribute's declarations.</summary>
        private Style Resolve(Style parent)
        {
            Style style = parent;
            (style.Opacity, style.DisplayNone) = (1, false);
            string declarations = null;
            foreach ((string name, string value) in _attributes)
            {
                if (name == "style")
                    declarations = value;
                else
                    Property(ref style, name, value, parent);
            }
            if (declarations != null)
            {
                foreach (string declaration in StripComments(declarations).Split(';'))
                {
                    int colon = declaration.IndexOf(':');
                    if (colon <= 0)
                        continue;
                    string value = declaration[(colon + 1)..].Trim();
                    if (value.EndsWith("!important", StringComparison.OrdinalIgnoreCase))
                        value = value[..^"!important".Length].TrimEnd();
                    Property(ref style, declaration[..colon].Trim().ToLowerInvariant(), value, parent);
                }
            }
            return style;
        }

        /// <summary>One property; a value that does not parse is ignored (SVG 1.1 §6.4, CSS's invalid declarations).</summary>
        private void Property(ref Style style, string name, string value, Style parent)
        {
            value = value.Trim();
            if (value.Equals("inherit", StringComparison.OrdinalIgnoreCase))
            {
                if (name == "opacity")
                    style.Opacity = parent.Opacity;
                return;
            }
            switch (name)
            {
                case "fill":
                    if (PaintOf(value) is Paint fill)
                        style.Fill = fill;
                    break;
                case "stroke":
                    if (PaintOf(value) is Paint stroke)
                        style.Stroke = stroke;
                    break;
                case "color":
                    if (Color(value) is uint color)
                        style.Color = color;
                    break;
                case "fill-opacity":
                    style.FillOpacity = Opacity(value) ?? style.FillOpacity;
                    break;
                case "stroke-opacity":
                    style.StrokeOpacity = Opacity(value) ?? style.StrokeOpacity;
                    break;
                case "opacity":
                    style.Opacity = Opacity(value) ?? style.Opacity;
                    break;
                case "fill-rule":
                    style.EvenOdd = value == "evenodd" || (value != "nonzero" && style.EvenOdd);
                    break;
                case "stroke-width":
                    float width = Length(value, Diagonal(1), out bool ok);
                    if (ok && width >= 0)
                        style.StrokeWidth = width;
                    break;
                case "stroke-miterlimit":
                    if (Number(value) is float limit && limit >= 1)
                        style.MiterLimit = limit;
                    break;
                case "stroke-linecap":
                    style.Cap = value switch { "butt" => SvgLineCap.Butt, "round" => SvgLineCap.Round, "square" => SvgLineCap.Square, _ => style.Cap };
                    break;
                case "stroke-linejoin":
                    style.Join = value switch { "miter" or "miter-clip" or "arcs" => SvgLineJoin.Miter, "round" => SvgLineJoin.Round, "bevel" => SvgLineJoin.Bevel, _ => style.Join };
                    break;
                case "display":
                    style.DisplayNone = value == "none";
                    break;
                case "visibility":
                    if (value is "visible" or "hidden" or "collapse")
                        style.Hidden = value != "visible";
                    break;
                case "clip-path" or "mask" or "filter" or "marker" or "marker-start" or "marker-mid" or "marker-end":
                    if (value != "none")
                        Skip(name);
                    break;
                case "stroke-dasharray":
                    if (value != "none")
                        Skip(name);
                    break;
                case "vector-effect" or "paint-order" or "mix-blend-mode" or "shape-rendering":
                    if (value is not ("none" or "normal" or "auto"))
                        Skip($"{name}: {value}");
                    break;
            }
        }

        /// <summary>none, currentColor, a colour, or a paint server's url() with its fallback; null when it does not parse.</summary>
        private Paint? PaintOf(string value)
        {
            if (value == "none")
                return new Paint(PaintKind.None, 0);
            if (value.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
                return new Paint(PaintKind.CurrentColor, 0);
            if (value.StartsWith("url(", StringComparison.OrdinalIgnoreCase))
            {
                Skip("paint servers (gradients, patterns)");
                int close = value.IndexOf(')');
                string fallback = close < 0 ? "" : value[(close + 1)..].Trim();
                return fallback.Length > 0 ? PaintOf(fallback) : new Paint(PaintKind.None, 0);
            }
            return Color(value) is uint rgba ? new Paint(PaintKind.Color, rgba) : null;
        }

        /// <summary>A CSS colour as 0xRRGGBBAA: a name, transparent, #rgb[a], #rrggbb[aa], rgb() or rgba(); null otherwise.</summary>
        internal static uint? Color(string value)
        {
            value = value.Trim();
            if (value.Length == 0)
                return null;
            if (value[0] == '#')
            {
                ReadOnlySpan<char> hex = value.AsSpan(1);
                if (hex.Length is not (3 or 4 or 6 or 8) || !uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint digits))
                    return null;
                return hex.Length switch
                {
                    3 => Twice(digits >> 8) << 24 | Twice(digits >> 4) << 16 | Twice(digits) << 8 | 0xFF,
                    4 => Twice(digits >> 12) << 24 | Twice(digits >> 8) << 16 | Twice(digits >> 4) << 8 | Twice(digits),
                    6 => digits << 8 | 0xFF,
                    _ => digits,
                };
            }
            if (value.Equals("transparent", StringComparison.OrdinalIgnoreCase))
                return 0;
            int open = value.IndexOf('(');
            if (open > 0 && value[^1] == ')')
            {
                string function = value[..open].Trim().ToLowerInvariant();
                if (function is not ("rgb" or "rgba"))
                    return null;
                string[] parts = value[(open + 1)..^1].Replace(',', ' ').Replace('/', ' ').Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length is not (3 or 4))
                    return null;
                uint rgba = 0;
                for (int i = 0; i < parts.Length; i++)
                {
                    bool percent = parts[i].EndsWith('%');
                    if (!float.TryParse(percent ? parts[i][..^1] : parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float n))
                        return null;
                    float unit = i == 3 ? (percent ? n / 100 : n) : (percent ? n / 100 : n / 255);
                    rgba |= (uint)MathF.Round(Math.Clamp(unit, 0, 1) * 255) << (24 - 8 * i);
                }
                return parts.Length == 3 ? rgba | 0xFF : rgba;
            }
            return NamedColors.Find(value.ToLowerInvariant(), out uint rgb) ? rgb << 8 | 0xFF : null;
        }

        private static uint Twice(uint nibble) => (nibble & 0xF) * 0x11;

        private static float? Opacity(string value)
        {
            bool percent = value.EndsWith('%');
            return float.TryParse(percent ? value[..^1] : value, NumberStyles.Float, CultureInfo.InvariantCulture, out float n)
                ? Math.Clamp(percent ? n / 100 : n, 0, 1)
                : null;
        }

        private static float? Number(string value)
            => float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float n) && float.IsFinite(n) ? n : null;

        // ---- lengths ----

        /// <summary>A length in user units (CSS px): a number, an absolute unit, em and ex at the 16 px default, or a percentage of <paramref name="percentBasis"/>.</summary>
        internal static float Length(string value, float percentBasis, out bool ok)
        {
            ok = false;
            if (value == null)
                return 0;
            value = value.Trim();
            int end = value.Length;
            while (end > 0 && (char.IsAsciiLetter(value[end - 1]) || value[end - 1] == '%'))
                end--;
            if (!float.TryParse(value.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out float n) || !float.IsFinite(n))
                return 0;
            float scale = value[end..].ToLowerInvariant() switch
            {
                "" or "px" => 1,
                "%" => percentBasis / 100,
                "pt" => 4 / 3f,
                "pc" => 16,
                "in" => 96,
                "cm" => 96 / 2.54f,
                "mm" => 96 / 25.4f,
                "q" => 96 / 101.6f,
                "em" => 16,
                "ex" => 8,
                _ => float.NaN,
            };
            ok = !float.IsNaN(scale);
            return ok ? n * scale : 0;
        }

        private float X(string value) => Length(value, _viewportWidth, out _);

        private float Y(string value) => Length(value, _viewportHeight, out _);

        /// <summary>A length whose percentage is of the viewport's normalised diagonal (SVG 1.1 §7.10): radii and stroke widths.</summary>
        private float Diagonal(string value) => Length(value, Diagonal(1), out _);

        private float Diagonal(float fraction) => fraction * MathF.Sqrt((_viewportWidth * _viewportWidth + _viewportHeight * _viewportHeight) / 2);

        /// <summary>A radius that may be auto (absent, or "auto"): NaN then.</summary>
        private float Auto(string value, bool horizontal)
        {
            if (value == null || value.Trim() == "auto")
                return float.NaN;
            float length = Length(value, horizontal ? _viewportWidth : _viewportHeight, out bool ok);
            return ok && length >= 0 ? length : float.NaN;
        }

        /// <summary>The root's width or height in CSS px; NaN when absent, auto, a percentage or not a length.</summary>
        internal static float RootLength(string value)
        {
            if (value == null || value.TrimEnd().EndsWith('%'))
                return float.NaN;
            float length = Length(value, 0, out bool ok);
            return ok && length >= 0 ? length : float.NaN;
        }

        internal static (float, float, float, float)? ViewBox(string value)
        {
            if (value == null)
                return null;
            string[] parts = value.Replace(',', ' ').Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 4)
                return null;
            var numbers = new float[4];
            for (int i = 0; i < 4; i++)
            {
                if (Number(parts[i]) is not float n)
                    return null;
                numbers[i] = n;
            }
            return numbers[2] > 0 && numbers[3] > 0 ? (numbers[0], numbers[1], numbers[2], numbers[3]) : null;
        }

        internal static SvgAspect AspectRatio(string value)
        {
            if (value == null)
                return SvgAspect.Default;
            string[] words = value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            int at = words.Length > 0 && words[0] == "defer" ? 1 : 0;
            if (at >= words.Length)
                return SvgAspect.Default;
            bool slice = at + 1 < words.Length && words[at + 1] == "slice";
            string align = words[at];
            if (align == "none")
                return new SvgAspect(true, 0, 0, false);
            if (align.Length != 8 || !align.StartsWith('x') || align[4] != 'Y')
                return SvgAspect.Default;
            byte Axis(string part) => part switch { "Min" => 0, "Mid" => 1, "Max" => 2, _ => 255 };
            byte x = Axis(align.Substring(1, 3)), y = Axis(align.Substring(5, 3));
            return x == 255 || y == 255 ? SvgAspect.Default : new SvgAspect(false, x, y, slice);
        }

        /// <summary>A transform list (SVG 1.1 §7.6): matrix, translate, scale, rotate, skewX and skewY, applied left to right; null when it does not parse.</summary>
        internal static Affine? Transform(string list)
        {
            Affine result = Affine.Identity;
            int at = 0;
            Span<float> a = stackalloc float[6];
            while (true)
            {
                while (at < list.Length && (char.IsWhiteSpace(list[at]) || list[at] == ','))
                    at++;
                if (at == list.Length)
                    return result;
                int open = list.IndexOf('(', at), close = open < 0 ? -1 : list.IndexOf(')', open);
                if (close < 0)
                    return null;
                string name = list[at..open].Trim();
                int count = 0;
                var numbers = new SvgNumbers(list.AsSpan(open + 1, close - open - 1));
                while (numbers.Next(out float n))
                {
                    if (count == 6)
                        return null;
                    a[count++] = n;
                }
                if (!numbers.AtEnd)
                    return null;
                Affine? function = (name, count) switch
                {
                    ("matrix", 6) => new Affine(a[0], a[1], a[2], a[3], a[4], a[5]),
                    ("translate", 1) => Affine.Translation(a[0], 0),
                    ("translate", 2) => Affine.Translation(a[0], a[1]),
                    ("scale", 1) => Affine.Scaling(a[0], a[0]),
                    ("scale", 2) => Affine.Scaling(a[0], a[1]),
                    ("rotate", 1) => Affine.Rotation(a[0]),
                    ("rotate", 3) => Affine.Translation(a[1], a[2]).Then(Affine.Rotation(a[0])).Then(Affine.Translation(-a[1], -a[2])),
                    ("skewX", 1) => Affine.Skewing(a[0], 0),
                    ("skewY", 1) => Affine.Skewing(0, a[0]),
                    _ => null,
                };
                if (function is not Affine f)
                    return null;
                result = result.Then(f);
                at = close + 1;
            }
        }

        // ---- XML ----

        private enum Token { Start, End, Eof }

        /// <summary>The next start or end tag, its attributes in <see cref="_attributes"/>; text, comments, CDATA, processing instructions and doctypes passed over.</summary>
        private Token Next(out string name, out bool selfClosing)
        {
            (name, selfClosing) = (null, false);
            while (true)
            {
                int open = _text.IndexOf('<', _position);
                if (open < 0)
                {
                    _position = _text.Length;
                    return Token.Eof;
                }
                _position = open;
                if (At("<!--"))
                    PassTo("-->");
                else if (At("<![CDATA["))
                    PassTo("]]>");
                else if (At("<?"))
                    PassTo("?>");
                else if (At("<!"))
                    PassDoctype();
                else if (At("</"))
                {
                    _position += 2;
                    name = Name();
                    SkipSpace();
                    Expect('>');
                    return Token.End;
                }
                else
                {
                    _position++;
                    name = Name();
                    ReadAttributes(out selfClosing);
                    return Token.Start;
                }
            }
        }

        private void ReadAttributes(out bool selfClosing)
        {
            _attributes.Clear();
            while (true)
            {
                bool spaced = SkipSpace();
                if (_position >= _text.Length)
                    throw new InvalidDataException("a start tag is not closed");
                char c = _text[_position];
                if (c == '>')
                {
                    _position++;
                    selfClosing = false;
                    return;
                }
                if (c == '/')
                {
                    _position++;
                    Expect('>');
                    selfClosing = true;
                    return;
                }
                if (!spaced)
                    throw new InvalidDataException("attributes not separated by white space");
                string attribute = Name();
                SkipSpace();
                Expect('=');
                SkipSpace();
                char quote = _position < _text.Length ? _text[_position] : '\0';
                if (quote is not ('"' or '\''))
                    throw new InvalidDataException($"the value of {attribute} is not quoted");
                int end = _text.IndexOf(quote, _position + 1);
                if (end < 0)
                    throw new InvalidDataException($"the value of {attribute} is not closed");
                _attributes.Add((attribute, Unescape(_text.AsSpan(_position + 1, end - _position - 1))));
                _position = end + 1;
            }
        }

        private string Name()
        {
            int start = _position;
            while (_position < _text.Length && !char.IsWhiteSpace(_text[_position]) && _text[_position] is not ('>' or '/' or '=' or '<' or '"' or '\''))
                _position++;
            if (_position == start)
                throw new InvalidDataException("a tag or attribute without a name");
            return _text[start.._position];
        }

        /// <summary>An element's name in the SVG namespace: without the svg: prefix; null for another prefix.</summary>
        private static string LocalName(string name)
        {
            int colon = name.IndexOf(':');
            return colon < 0 ? name : name.StartsWith("svg:", StringComparison.Ordinal) ? name[4..] : null;
        }

        private string Attribute(string name)
        {
            foreach ((string n, string value) in _attributes)
            {
                if (n == name)
                    return value;
            }
            return null;
        }

        /// <summary>Passes over the content of an element and its end tag, nested elements counted, not followed.</summary>
        private void SkipContent(string name, bool selfClosing = false)
        {
            if (selfClosing)
                return;
            int depth = 1;
            while (depth > 0)
            {
                Token token = Next(out string tag, out bool closed);
                if (token == Token.Eof)
                    throw new InvalidDataException($"<{name}> is not closed");
                if (token == Token.End)
                    depth--;
                else if (!closed)
                    depth++;
            }
        }

        private bool At(string text) => string.CompareOrdinal(_text, _position, text, 0, text.Length) == 0;

        private void PassTo(string end)
        {
            int at = _text.IndexOf(end, _position + 2, StringComparison.Ordinal);
            if (at < 0)
                throw new InvalidDataException($"no {end} before the end");
            _position = at + end.Length;
        }

        /// <summary>A doctype, its internal subset passed over unread (no entity it declares is expanded).</summary>
        private void PassDoctype()
        {
            int close = _text.IndexOf('>', _position), bracket = _text.IndexOf('[', _position);
            if (bracket >= 0 && (close < 0 || bracket < close))
            {
                int end = _text.IndexOf("]", bracket, StringComparison.Ordinal);
                close = end < 0 ? -1 : _text.IndexOf('>', end);
            }
            if (close < 0)
                throw new InvalidDataException("a doctype is not closed");
            _position = close + 1;
        }

        private bool SkipSpace()
        {
            int start = _position;
            while (_position < _text.Length && char.IsWhiteSpace(_text[_position]))
                _position++;
            return _position > start;
        }

        private void Expect(char c)
        {
            if (_position >= _text.Length || _text[_position] != c)
                throw new InvalidDataException($"'{c}' expected");
            _position++;
        }

        /// <summary>XML's five entities and character references; anything else stays as written.</summary>
        private static string Unescape(ReadOnlySpan<char> value)
        {
            if (value.IndexOf('&') < 0)
                return value.ToString();
            var text = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                int semicolon = value[i] == '&' ? value[i..].IndexOf(';') : -1;
                if (semicolon > 1)
                {
                    ReadOnlySpan<char> entity = value.Slice(i + 1, semicolon - 1);
                    string replaced = entity switch
                    {
                        "lt" => "<", "gt" => ">", "amp" => "&", "quot" => "\"", "apos" => "'",
                        _ => entity[0] == '#' ? Reference(entity[1..]) : null,
                    };
                    if (replaced != null)
                    {
                        text.Append(replaced);
                        i += semicolon;
                        continue;
                    }
                }
                text.Append(value[i]);
            }
            return text.ToString();
        }

        private static string Reference(ReadOnlySpan<char> digits)
        {
            bool hex = digits.Length > 0 && digits[0] is 'x' or 'X';
            return int.TryParse(hex ? digits[1..] : digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out int code)
                && code is > 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF)
                ? char.ConvertFromUtf32(code)
                : null;
        }

        private static string StripComments(string css)
        {
            int open = css.IndexOf("/*", StringComparison.Ordinal);
            while (open >= 0)
            {
                int close = css.IndexOf("*/", open + 2, StringComparison.Ordinal);
                css = close < 0 ? css[..open] : css[..open] + " " + css[(close + 2)..];
                open = css.IndexOf("/*", StringComparison.Ordinal);
            }
            return css;
        }

        private void Skip(string what)
        {
            if (!_skipped.Contains(what))
                _skipped.Add(what);
        }

        private static string Shorten(string text) => text.Length > 40 ? text[..40] + "…" : text;
    }
}
