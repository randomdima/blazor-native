using System;
using BlazorNative.Css;

namespace BlazorNative.Style
{
    /// <summary>What lengths resolve against: the element's font size, the root's, and the viewport.</summary>
    internal readonly record struct ValueContext(float FontSize, float RootFontSize, float ViewportWidth, float ViewportHeight);

    /// <summary>
    /// Specified values to computed ones (CSS Cascade §4.4 and each property's "computed value" line): lengths to px,
    /// font sizes and weights resolved, currentcolor resolved, border widths snapped; percentages kept for layout.
    /// </summary>
    internal static class ValueComputer
    {
        /// <summary>The absolute-size keywords at a 16 px default, as Chromium's table has them (CSS Fonts §2.5).</summary>
        private static float AbsoluteSize(int keyword) => keyword switch
        {
            CssKeywords.XxSmall => 9,
            CssKeywords.XSmall => 10,
            CssKeywords.Small => 13,
            CssKeywords.Large => 18,
            CssKeywords.XLarge => 24,
            CssKeywords.XxLarge => 32,
            CssKeywords.XxxLarge => 48,
            _ => 16,
        };

        /// <summary>The ratio between neighbouring sizes that smaller and larger step by.</summary>
        private const float SizeStep = 1.2f;

        public static float Pixels(CssValue length, ValueContext context, float emBase) => length.Unit switch
        {
            CssUnit.Em => length.Number * emBase,
            CssUnit.Rem => length.Number * context.RootFontSize,
            CssUnit.Vw => length.Number * context.ViewportWidth / 100,
            CssUnit.Vh => length.Number * context.ViewportHeight / 100,
            _ => length.Number,
        };

        public static float FontSize(CssValue value, float parentFontSize, ValueContext context) => value.Kind switch
        {
            CssValueKind.Length => Pixels(value, context, parentFontSize),       // em on font-size is the parent's
            CssValueKind.Percentage => parentFontSize * value.Number / 100,
            CssValueKind.Sum => value.Number + parentFontSize * value.Percent / 100,
            CssValueKind.Calc when Evaluate(value, context, parentFontSize) is { Type: CalcType.Length } size => size.Value + parentFontSize * size.Percent / 100,
            CssValueKind.Keyword when value.Keyword == CssKeywords.Smaller => parentFontSize / SizeStep,
            CssValueKind.Keyword when value.Keyword == CssKeywords.Larger => parentFontSize * SizeStep,
            CssValueKind.Keyword => AbsoluteSize(value.Keyword),
            _ => parentFontSize,
        };

        /// <remarks>currentcolor stays a keyword (CSS Color 4 §6.4: it computes to itself), resolved against color where it is used.</remarks>
        /// <summary>A math function's value, its relative lengths resolved against <paramref name="emBase"/> and the context.</summary>
        private static CalcResult? Evaluate(CssValue value, ValueContext context, float emBase)
            => ((CalcNode)value.Data).Evaluate(new CalcBasis(emBase, context.RootFontSize, context.ViewportWidth, context.ViewportHeight));

        public static CssValue Compute(CssProperty property, CssValue value, ValueContext context, ComputedStyle parent)
        {
            if (value.Kind == CssValueKind.Calc)
                value = Evaluate(value, context, context.FontSize) is { } result ? CssValue.Of(result) : CssValue.Length(0, CssUnit.Px);
            switch (value.Kind)
            {
                case CssValueKind.Length:
                    value = CssValue.Length(Pixels(value, context, context.FontSize), CssUnit.Px);
                    break;
                case CssValueKind.LinearGradient:
                    return CssValue.Gradient(Gradient((LinearGradient)value.Data, context));
                case CssValueKind.Transform:
                case CssValueKind.List when property is CssProperty.TransformOrigin or CssProperty.ObjectPosition:
                case CssValueKind.Shadow:
                    return Absolute(value, context);
            }
            switch (property)
            {
                case CssProperty.FontWeight:
                    return CssValue.FromNumber(Weight(value, parent?[CssProperty.FontWeight].Number ?? 400));
                case CssProperty.LineHeight when value.Kind == CssValueKind.Percentage:
                    return CssValue.Length(context.FontSize * value.Number / 100, CssUnit.Px);
                case CssProperty.WordSpacing when value.IsKeyword(CssKeywords.Normal):
                    return CssValue.Length(0, CssUnit.Px);         // word-spacing's normal is 0 (CSS Text 3 §8.1); letter-spacing keeps normal
                case CssProperty.LineHeight when value.Kind == CssValueKind.Sum:
                    return CssValue.Length(value.Number + context.FontSize * value.Percent / 100, CssUnit.Px);
                case CssProperty.BorderTopWidth or CssProperty.BorderRightWidth or CssProperty.BorderBottomWidth or CssProperty.BorderLeftWidth or CssProperty.OutlineWidth:
                    return CssValue.Length(BorderWidth(value), CssUnit.Px);
            }
            return value;
        }

        /// <summary>
        /// A transform's, an origin's or a shadow's lengths in px: the value itself when it has none to resolve, so a restyle
        /// shares the declared or substituted object (Tech-Debt S63, Performance-Plan.md P19); computed values are never
        /// written into.
        /// </summary>
        private static CssValue Absolute(CssValue value, ValueContext context)
        {
            if (value.Kind == CssValueKind.Transform)
            {
                TransformFunction[] functions = ((TransformList)value.Data).Functions;
                TransformFunction[] resolved = null;
                for (int f = 0; f < functions.Length; f++)
                {
                    if (!AnyRelative(functions[f].Arguments))
                        continue;
                    resolved ??= (TransformFunction[])functions.Clone();
                    resolved[f] = functions[f] with { Arguments = Lengths(functions[f].Arguments, context) };
                }
                return resolved == null ? value : CssValue.Transform(new TransformList(resolved));
            }
            if (value.Kind == CssValueKind.Shadow)
            {
                BoxShadow[] shadows = ((ShadowList)value.Data).Shadows;
                BoxShadow[] resolved = null;
                for (int s = 0; s < shadows.Length; s++)
                {
                    BoxShadow shadow = shadows[s];
                    if (!IsRelative(shadow.OffsetX) && !IsRelative(shadow.OffsetY) && !IsRelative(shadow.Blur) && !IsRelative(shadow.Spread))
                        continue;
                    resolved ??= (BoxShadow[])shadows.Clone();
                    resolved[s] = shadow with { OffsetX = Length(shadow.OffsetX, context), OffsetY = Length(shadow.OffsetY, context), Blur = Length(shadow.Blur, context), Spread = Length(shadow.Spread, context) };
                }
                return resolved == null ? value : CssValue.Shadows(new ShadowList(resolved));
            }
            CssValue[] items = ((ValueList)value.Data).Items;
            return AnyRelative(items) ? CssValue.List(new ValueList(Lengths(items, context))) : value;
        }

        /// <summary>What <see cref="Length"/> changes: a math function, or a length in a unit other than px.</summary>
        private static bool IsRelative(CssValue value) => value.Kind == CssValueKind.Calc || (value.Kind == CssValueKind.Length && value.Unit != CssUnit.Px);

        private static bool AnyRelative(CssValue[] values)
        {
            foreach (CssValue value in values)
            {
                if (IsRelative(value))
                    return true;
            }
            return false;
        }

        private static CssValue[] Lengths(CssValue[] values, ValueContext context)
        {
            var resolved = new CssValue[values.Length];
            for (int i = 0; i < values.Length; i++)
                resolved[i] = Length(values[i], context);
            return resolved;
        }

        private static CssValue Length(CssValue value, ValueContext context) => value.Kind switch
        {
            CssValueKind.Length => CssValue.Length(Pixels(value, context, context.FontSize), CssUnit.Px),
            CssValueKind.Calc => Evaluate(value, context, context.FontSize) is { } result ? CssValue.Of(result) : CssValue.Length(0, CssUnit.Px),
            _ => value,
        };

        /// <summary>bolder and lighter step from the parent's weight (CSS Fonts §2.2's table).</summary>
        private static float Weight(CssValue value, float parent)
        {
            if (value.Kind == CssValueKind.Number)
                return value.Number;
            return value.Keyword switch
            {
                CssKeywords.Bold => 700,
                CssKeywords.Bolder => parent < 350 ? 400 : parent < 550 ? 700 : 900,
                CssKeywords.Lighter => parent < 100 ? parent : parent < 550 ? 100 : parent < 750 ? 400 : 700,
                _ => 400,
            };
        }

        /// <summary>thin, medium, thick as 1, 3, 5 px; a width between 0 and 1 px is 1, a larger one floored to whole pixels (CSS Values 4 §6.1).</summary>
        private static float BorderWidth(CssValue value)
        {
            float width = value.Kind == CssValueKind.Keyword ? value.Keyword == CssKeywords.Thin ? 1 : value.Keyword == CssKeywords.Thick ? 5 : 3 : value.Number;
            return width <= 0 ? 0 : width < 1 ? 1 : MathF.Floor(width);
        }

        private static LinearGradient Gradient(LinearGradient gradient, ValueContext context)
        {
            var stops = new ColorStop[gradient.Stops.Length];
            for (int i = 0; i < stops.Length; i++)
            {
                ColorStop stop = gradient.Stops[i];
                CssValue position = stop.Position.Kind == CssValueKind.Length ? CssValue.Length(Pixels(stop.Position, context, context.FontSize), CssUnit.Px) : stop.Position;
                stops[i] = new ColorStop(stop.Color, position);
            }
            return gradient with { Stops = stops };
        }

        /// <summary>The adjustments that look at several properties at once, in the groups <paramref name="groups"/> says were computed.</summary>
        public static void Adjust(CssValue[] computed, ComputedStyle parent, bool isRoot, int groups)
        {
            if ((groups & 1 << (int)CssGroup.Border) != 0)
            {
                // A border whose style is none or hidden has no width (CSS Backgrounds §3.3).
                ZeroWidth(computed, CssProperty.BorderTopStyle, CssProperty.BorderTopWidth);
                ZeroWidth(computed, CssProperty.BorderRightStyle, CssProperty.BorderRightWidth);
                ZeroWidth(computed, CssProperty.BorderBottomStyle, CssProperty.BorderBottomWidth);
                ZeroWidth(computed, CssProperty.BorderLeftStyle, CssProperty.BorderLeftWidth);
            }
            if ((groups & 1 << (int)CssGroup.Box) == 0)
                return;

            // visible and clip pair only with each other: beside anything else, visible becomes auto and clip hidden (CSS Overflow §3.1).
            CssValue x = computed[(int)CssProperty.OverflowX], y = computed[(int)CssProperty.OverflowY];
            if (Plain(x) != Plain(y))
            {
                computed[(int)CssProperty.OverflowX] = Paired(x);
                computed[(int)CssProperty.OverflowY] = Paired(y);
            }

            // Blockification (CSS Display §2.7): the root, absolutely positioned boxes, and flex items.
            int position = computed[(int)CssProperty.Position].Keyword;
            int parentDisplay = parent?[CssProperty.Display].Keyword ?? AtomTable.None;
            if (isRoot || position is CssKeywords.Absolute or CssKeywords.Fixed || parentDisplay is CssKeywords.Flex or CssKeywords.InlineFlex)
            {
                int display = computed[(int)CssProperty.Display].Keyword;
                int blockified = display switch
                {
                    CssKeywords.Inline or CssKeywords.InlineBlock => CssKeywords.Block,
                    CssKeywords.InlineFlex => CssKeywords.Flex,
                    _ => display,
                };
                computed[(int)CssProperty.Display] = CssValue.FromKeyword(blockified);
            }
        }

        private static bool Plain(CssValue overflow) => overflow.Keyword is CssKeywords.Visible or CssKeywords.Clip;

        private static CssValue Paired(CssValue overflow) => overflow.Keyword switch
        {
            CssKeywords.Visible => CssValue.FromKeyword(CssKeywords.Auto),
            CssKeywords.Clip => CssValue.FromKeyword(CssKeywords.Hidden),
            _ => overflow,
        };

        private static void ZeroWidth(CssValue[] computed, CssProperty style, CssProperty width)
        {
            if (computed[(int)style].Keyword is CssKeywords.None or CssKeywords.Hidden)
                computed[(int)width] = CssValue.Length(0, CssUnit.Px);
        }
    }
}
