using System;

namespace BlazorNative.Css
{
    public enum CssValueKind : byte
    {
        None,
        Keyword,
        Length,
        Percentage,
        Number,
        Color,
        LinearGradient,
        FontFamilies,

        /// <summary>The value contains var(): kept as text, parsed after substitution at computed-value time (§4.4).</summary>
        Unresolved,

        /// <summary>The CSS-wide keywords; a shorthand also sets the longhands it leaves out to <see cref="Initial"/>.</summary>
        Initial,
        Inherit,
        Unset,

        /// <summary>A time (Interaction-Plan.md U3.6): <see cref="CssValue.Number"/> in seconds.</summary>
        Time,

        /// <summary>A timing function written as a function: a <see cref="TimingFunction"/> in <see cref="CssValue.Data"/>.</summary>
        Timing,

        /// <summary>A comma-separated list (the transition and animation longhands): a <see cref="ValueList"/> in <see cref="CssValue.Data"/>.</summary>
        List,

        /// <summary>A transform (Interaction-Plan.md §4.8): a <see cref="TransformList"/> in <see cref="CssValue.Data"/>.</summary>
        Transform,

        /// <summary>A <c>box-shadow</c> other than none: a <see cref="ShadowList"/> in <see cref="CssValue.Data"/>.</summary>
        Shadow,

        /// <summary>A <c>content</c> other than none or normal: a <see cref="ContentList"/> in <see cref="CssValue.Data"/>.</summary>
        Content,

        /// <summary>A math function with relative lengths, as declared: a <see cref="CalcNode"/> in <see cref="CssValue.Data"/>, resolved at the computed-value step.</summary>
        Calc,

        /// <summary>
        /// A length plus a percentage, what <c>calc()</c> mixing them comes to: <see cref="CssValue.Number"/> px plus
        /// <see cref="CssValue.Percent"/>% of the property's basis, added at layout.
        /// </summary>
        Sum,

        /// <summary>An image by URL (<c>url()</c>, Hosting-Model-Plan.md HM4): a <see cref="CssUrl"/> in <see cref="CssValue.Data"/>.</summary>
        Url,

        /// <summary>A <c>cursor</c> with images before its keyword (Mirror-Plan.md N9): a <see cref="CursorList"/> in <see cref="CssValue.Data"/>.</summary>
        Cursor,
    }

    /// <summary>
    /// A <c>url()</c> as written, and where it resolves from: its sheet's location (null for the document's, as for a
    /// style attribute or a value substituted from a custom property). Loaded through the resource port when painted.
    /// </summary>
    public sealed record CssUrl(string Url, string Base)
    {
        public override string ToString() => $"url({Url})";
    }

    /// <summary>
    /// One image of <c>cursor</c> (CSS UI 4 §5.1): its URL and the hot spot written after it, in the image's CSS px; NaN
    /// when left out, so the image's own hot spot is used.
    /// </summary>
    public readonly record struct CursorUrl(string Url, float HotX, float HotY)
    {
        public bool HasHotSpot => !float.IsNaN(HotX);
    }

    /// <summary>
    /// A <c>cursor</c> with images: the first of <see cref="Images"/> the platform can show, else the keyword
    /// <see cref="Fallback"/> (an atom), which the grammar requires last.
    /// </summary>
    public sealed class CursorList(CursorUrl[] images, int fallback) : IEquatable<CursorList>
    {
        public CursorUrl[] Images { get; } = images;
        public int Fallback { get; } = fallback;

        public bool Equals(CursorList other) => other != null && Fallback == other.Fallback && Images.AsSpan().SequenceEqual(other.Images);

        public override bool Equals(object obj) => obj is CursorList other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Fallback, Images.Length);

        public override string ToString() => $"{Images.Length} cursor images, keyword {Fallback}";
    }

    /// <summary>One part of <c>content</c>: a string, or <c>attr()</c> of the attribute whose atom is <see cref="Attribute"/>.</summary>
    public readonly record struct ContentPart(string Text, int Attribute = AtomTable.None);

    /// <summary>What <c>content</c> generates (CSS Generated Content 3 §1): its parts, concatenated.</summary>
    public sealed class ContentList(ContentPart[] parts) : IEquatable<ContentList>
    {
        public ContentPart[] Parts { get; } = parts;

        public bool Equals(ContentList other) => other != null && Parts.AsSpan().SequenceEqual(other.Parts);

        public override bool Equals(object obj) => obj is ContentList other && Equals(other);

        public override int GetHashCode() => Parts.Length;
    }

    /// <summary>
    /// One shadow of <c>box-shadow</c> (CSS Backgrounds 3 §7.1): its offsets, blur radius and spread as lengths (px once
    /// computed), its colour (a colour, or the currentcolor keyword), and whether it is inset.
    /// </summary>
    public sealed record BoxShadow(CssValue OffsetX, CssValue OffsetY, CssValue Blur, CssValue Spread, CssValue Color, bool Inset);

    /// <summary>A <c>box-shadow</c>'s shadows as written, the first painted on top.</summary>
    public sealed class ShadowList(BoxShadow[] shadows) : IEquatable<ShadowList>
    {
        public BoxShadow[] Shadows { get; } = shadows;

        public bool Equals(ShadowList other) => other != null && Shadows.AsSpan().SequenceEqual(other.Shadows);

        public override bool Equals(object obj) => obj is ShadowList other && Equals(other);

        public override int GetHashCode() => Shadows.Length;
    }

    /// <summary>The 2D transform functions of the subset (CSS Transforms 1 §12).</summary>
    public enum TransformKind : byte
    {
        Translate,
        TranslateX,
        TranslateY,
        Scale,
        ScaleX,
        ScaleY,
        Rotate,
        Matrix,
        Skew,
        SkewX,
        SkewY,
    }

    /// <summary>
    /// One transform function and its arguments: lengths or percentages for translations (percentages of the border box),
    /// numbers for scales and matrices, and angles for rotations and skews as numbers of degrees.
    /// </summary>
    public sealed record TransformFunction(TransformKind Kind, CssValue[] Arguments)
    {
        public bool Equals(TransformFunction other) => other != null && Kind == other.Kind && Arguments.AsSpan().SequenceEqual(other.Arguments);

        public override int GetHashCode() => (int)Kind;
    }

    /// <summary>A transform's functions, applied left to right as written (the leftmost outermost).</summary>
    public sealed class TransformList(TransformFunction[] functions) : IEquatable<TransformList>
    {
        public TransformFunction[] Functions { get; } = functions;

        public bool Equals(TransformList other) => other != null && Functions.AsSpan().SequenceEqual(other.Functions);

        public override bool Equals(object obj) => obj is TransformList other && Equals(other);

        public override int GetHashCode() => Functions.Length;
    }

    /// <summary><c>cubic-bezier(x1, y1, x2, y2)</c>, or <c>steps(count, position)</c> with the position a keyword atom (CSS Easing 1).</summary>
    public sealed record TimingFunction(bool Steps, float X1, float Y1, float X2, float Y2, int Count, int Position);

    /// <summary>A list value's items, compared item by item so that equal lists share computed groups.</summary>
    public sealed class ValueList(CssValue[] items) : IEquatable<ValueList>
    {
        public CssValue[] Items { get; } = items;

        public bool Equals(ValueList other) => other != null && Items.AsSpan().SequenceEqual(other.Items);

        public override bool Equals(object obj) => obj is ValueList other && Equals(other);

        public override int GetHashCode() => Items.Length;
    }

    /// <summary>The length units of the subset (Design.md §3.4); percentages are their own kind.</summary>
    public enum CssUnit : byte
    {
        Px,
        Em,
        Rem,
        Vw,
        Vh,

        /// <summary>The primary font's "0" advance and x-height (CSS Values 4 §6.1.1; Web-Pages-Plan.md WE18), from <see cref="FontUnits"/>, else half an em.</summary>
        Ch,
        Ex,
    }

    /// <summary>
    /// The font-relative units' bases for one element (CSS Values 4 §6.1.1): its primary font's "0" advance and x-height
    /// in px, looked up when a ch or ex length is first met (Web-Pages-Plan.md WE18).
    /// </summary>
    public abstract class FontUnits
    {
        public abstract float Ch { get; }
        public abstract float Ex { get; }
    }

    /// <summary>The units' names: the one place a unit is spelled.</summary>
    internal static class CssUnits
    {
        /// <summary>The length unit named <paramref name="name"/>, in any ASCII case; null for any other.</summary>
        public static CssUnit? Length(ReadOnlySpan<char> name)
            => name.Equals("px", StringComparison.OrdinalIgnoreCase) ? CssUnit.Px
                : name.Equals("em", StringComparison.OrdinalIgnoreCase) ? CssUnit.Em
                : name.Equals("rem", StringComparison.OrdinalIgnoreCase) ? CssUnit.Rem
                : name.Equals("vw", StringComparison.OrdinalIgnoreCase) ? CssUnit.Vw
                : name.Equals("vh", StringComparison.OrdinalIgnoreCase) ? CssUnit.Vh
                : name.Equals("ch", StringComparison.OrdinalIgnoreCase) ? CssUnit.Ch
                : name.Equals("ex", StringComparison.OrdinalIgnoreCase) ? CssUnit.Ex
                : null;

        /// <summary>Degrees in one <paramref name="name"/> of angle; NaN for a unit that is not one.</summary>
        public static double DegreesPer(ReadOnlySpan<char> name)
            => name.Equals("deg", StringComparison.OrdinalIgnoreCase) ? 1
                : name.Equals("rad", StringComparison.OrdinalIgnoreCase) ? 180 / Math.PI
                : name.Equals("grad", StringComparison.OrdinalIgnoreCase) ? 0.9
                : name.Equals("turn", StringComparison.OrdinalIgnoreCase) ? 360
                : double.NaN;
    }

    /// <summary>
    /// A declared value, typed when parsed so the cascade does no parsing (UI-Engine-Plan.md §4.4): a keyword atom, a
    /// length with its unit, a percentage or number, a colour, or a gradient, font list or unresolved text in <see cref="Data"/>.
    /// </summary>
    public readonly struct CssValue : IEquatable<CssValue>
    {
        /// <summary>A value from its fields, as a declaration keeps them (<see cref="CssDeclaration"/>).</summary>
        internal static CssValue Of(CssValueKind kind, float number, CssUnit unit, int keyword, uint rgba, object data) => new CssValue(kind, number, unit, keyword, rgba, data);

        private CssValue(CssValueKind kind, float number = 0, CssUnit unit = CssUnit.Px, int keyword = AtomTable.None, uint rgba = 0, object data = null)
        {
            Kind = kind;
            Number = number;
            Unit = unit;
            Keyword = keyword;
            Rgba = rgba;
            Data = data;
        }

        public CssValueKind Kind { get; }

        /// <summary>A length's, percentage's (as written: 50 for 50%) or number's value.</summary>
        public float Number { get; }

        public CssUnit Unit { get; }
        public int Keyword { get; }

        /// <summary>A colour as 0xRRGGBBAA, not premultiplied.</summary>
        public uint Rgba { get; }

        public object Data { get; }

        public static readonly CssValue Initial = new CssValue(CssValueKind.Initial);
        public static readonly CssValue Inherit = new CssValue(CssValueKind.Inherit);
        public static readonly CssValue Unset = new CssValue(CssValueKind.Unset);

        public static CssValue FromKeyword(int atom) => new CssValue(CssValueKind.Keyword, keyword: atom);
        public static CssValue Length(float value, CssUnit unit) => new CssValue(CssValueKind.Length, value, unit);
        public static CssValue Percentage(float value) => new CssValue(CssValueKind.Percentage, value);
        public static CssValue FromNumber(float value) => new CssValue(CssValueKind.Number, value);
        public static CssValue Color(uint rgba) => new CssValue(CssValueKind.Color, rgba: rgba);
        public static CssValue Gradient(LinearGradient gradient) => new CssValue(CssValueKind.LinearGradient, data: gradient);
        public static CssValue Families(FontFamily[] families) => new CssValue(CssValueKind.FontFamilies, data: families);
        public static CssValue Pending(UnresolvedValue value) => new CssValue(CssValueKind.Unresolved, data: value);
        public static CssValue Seconds(float seconds) => new CssValue(CssValueKind.Time, seconds);
        public static CssValue Timing(TimingFunction function) => new CssValue(CssValueKind.Timing, data: function);
        public static CssValue List(ValueList list) => new CssValue(CssValueKind.List, data: list);
        public static CssValue Transform(TransformList transform) => new CssValue(CssValueKind.Transform, data: transform);
        public static CssValue Shadows(ShadowList shadows) => new CssValue(CssValueKind.Shadow, data: shadows);
        public static CssValue Contents(ContentList content) => new CssValue(CssValueKind.Content, data: content);
        public static CssValue Expression(CalcNode node) => new CssValue(CssValueKind.Calc, data: node);
        public static CssValue Sum(float pixels, float percent) => new CssValue(CssValueKind.Sum, pixels, rgba: BitConverter.SingleToUInt32Bits(percent));
        public static CssValue Image(CssUrl url) => new CssValue(CssValueKind.Url, data: url);
        public static CssValue Cursors(CursorList cursor) => new CssValue(CssValueKind.Cursor, data: cursor);

        /// <summary>A <see cref="CssValueKind.Sum"/>'s percentage.</summary>
        public float Percent => Kind == CssValueKind.Sum ? BitConverter.UInt32BitsToSingle(Rgba) : 0;

        /// <summary>
        /// A math function's result as the value it stands for: a number, an angle (a number of degrees, as angles are kept),
        /// a length, a percentage, or a sum of the last two.
        /// </summary>
        public static CssValue Of(CalcResult result)
            => result.Type != CalcType.Length ? FromNumber(result.Value)
                : result.Percent == 0 ? Length(result.Value, CssUnit.Px)
                : result.Value == 0 ? Percentage(result.Percent)
                : Sum(result.Value, result.Percent);

        public bool IsKeyword(int atom) => Kind == CssValueKind.Keyword && Keyword == atom;

        /// <summary>Equal values, a font list compared family by family (equal values share groups, §4.5).</summary>
        public bool Equals(CssValue other) => Kind == other.Kind && Number.Equals(other.Number) && Unit == other.Unit && Keyword == other.Keyword
                                              && Rgba == other.Rgba
                                              && (Data is FontFamily[] families && other.Data is FontFamily[] others ? families.AsSpan().SequenceEqual(others) : Equals(Data, other.Data));

        public override bool Equals(object obj) => obj is CssValue other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Kind, Number, Unit, Keyword, Rgba, Data is FontFamily[] families ? families.Length : Data);

        public override string ToString() => Kind switch
        {
            CssValueKind.Length => $"{Number}{Unit.ToString().ToLowerInvariant()}",
            CssValueKind.Percentage => $"{Number}%",
            CssValueKind.Number => Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CssValueKind.Color => $"#{Rgba:x8}",
            CssValueKind.Keyword => $"keyword {Keyword}",
            _ => Data?.ToString() ?? Kind.ToString().ToLowerInvariant(),
        };
    }

    /// <summary>A family name, or a generic family (serif, sans-serif, monospace, …) as its keyword atom.</summary>
    public readonly record struct FontFamily(string Name, int Generic = AtomTable.None)
    {
        public bool IsGeneric => Generic != AtomTable.None;
    }

    /// <summary>A colour stop: a colour (or currentcolor) and an optional position (a length or percentage; None when left out).</summary>
    public readonly record struct ColorStop(CssValue Color, CssValue Position);

    /// <summary>
    /// linear-gradient(): an angle in degrees (CSS's: 0 points up, clockwise; "to bottom", the default, is 180), or a
    /// corner, whose angle depends on the box and is found at paint time.
    /// </summary>
    public sealed record LinearGradient(float AngleDegrees, GradientCorner Corner, ColorStop[] Stops)
    {
        public bool Equals(LinearGradient other) => other != null && AngleDegrees.Equals(other.AngleDegrees) && Corner == other.Corner && Stops.AsSpan().SequenceEqual(other.Stops);

        public override int GetHashCode() => HashCode.Combine(AngleDegrees, Corner, Stops.Length);

        public override string ToString() => $"linear-gradient({(Corner != GradientCorner.None ? Corner : AngleDegrees + "deg")}, {Stops.Length} stops)";
    }

    public enum GradientCorner : byte
    {
        None,
        TopLeft,
        TopRight,
        BottomRight,
        BottomLeft,
    }

    /// <summary>
    /// A value that contains var(): its text, substituted and parsed at computed-value time. Set through a shorthand, it
    /// is the shorthand's whole value, and <see cref="Shorthand"/> says which (each longhand takes its part once substituted).
    /// </summary>
    public sealed record UnresolvedValue(string Text, int Shorthand = -1)
    {
        /// <summary>The value compiled for typed substitution, once, by the first style that needs it; <see cref="VarTemplate.None"/> when it does not compile.</summary>
        internal VarTemplate Template { get; set; }

        public bool Equals(UnresolvedValue other) => other != null && Text == other.Text && Shorthand == other.Shorthand;

        public override int GetHashCode() => HashCode.Combine(Text, Shorthand);

        public override string ToString() => Text;
    }
}
