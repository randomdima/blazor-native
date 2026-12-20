using System;
using System.Collections.Generic;
using BlazorNative.Css;

namespace BlazorNative.Style
{
    /// <summary>
    /// What lengths resolve against: the element's font size, the root's and the viewport, all in device px, and the zoom
    /// absolute lengths are multiplied by to reach device px (the device pixel ratio, HiDPI-Plan.md §3.1 C).
    /// </summary>
    internal readonly record struct ValueContext(float FontSize, float RootFontSize, float ViewportWidth, float ViewportHeight, float Zoom, ZoomedValues Zoomed = null, FontUnits Units = null);

    /// <summary>
    /// Transforms, origins and shadows whose lengths are all px, zoomed, kept by the identity of the object they were
    /// zoomed from: their result depends on the zoom alone, so restyles share one object at a ratio as they share the
    /// declared one at 1 (Tech-Debt S83, HiDPI-Plan.md H5). Emptied when the zoom changes and when full.
    /// </summary>
    /// <remarks>
    /// Declared and attribute values are long-lived and shared, so they hit. A value substituted anew per element (a px
    /// var() in a transform) misses and is held until the next emptying: no worse than the copy it would be anyway.
    /// </remarks>
    internal sealed class ZoomedValues
    {
        private const int Limit = 4096;
        private readonly Dictionary<object, CssValue> _values = new Dictionary<object, CssValue>(ReferenceEqualityComparer.Instance);
        private float _zoom = 1;

        public bool TryGet(object declared, float zoom, out CssValue zoomed)
        {
            if (zoom != _zoom)
            {
                _values.Clear();
                _zoom = zoom;
            }
            return _values.TryGetValue(declared, out zoomed);
        }

        public void Add(object declared, CssValue zoomed)
        {
            if (_values.Count >= Limit)
                _values.Clear();
            _values[declared] = zoomed;
        }
    }

    /// <summary>
    /// Specified values to computed ones (CSS Cascade §4.4 and each property's "computed value" line): lengths to px,
    /// font sizes and weights resolved, currentcolor resolved, border widths snapped; percentages kept for layout.
    /// </summary>
    /// <remarks>
    /// Computed lengths are device px: absolute ones are multiplied by <see cref="ValueContext.Zoom"/> here, and only here,
    /// as Blink applies its device scale factor as zoom. em, rem and the viewport units resolve against bases already in
    /// device px and are not multiplied again; a math function's px are zoomed as it is evaluated, so its result is not.
    /// </remarks>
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
            CssUnit.Ch => length.Number * (context.Units?.Ch ?? emBase / 2),
            CssUnit.Ex => length.Number * (context.Units?.Ex ?? emBase / 2),
            _ => length.Number * context.Zoom,
        };

        public static float FontSize(CssValue value, float parentFontSize, ValueContext context) => value.Kind switch
        {
            CssValueKind.Length => Pixels(value, context, parentFontSize),       // em on font-size is the parent's
            CssValueKind.Percentage => parentFontSize * value.Number / 100,
            CssValueKind.Sum => value.Number * context.Zoom + parentFontSize * value.Percent / 100,
            CssValueKind.Calc when Evaluate(value, context, parentFontSize) is { Type: CalcType.Length } size => size.Value + parentFontSize * size.Percent / 100,
            CssValueKind.Keyword when value.Keyword == CssKeywords.Smaller => parentFontSize / SizeStep,
            CssValueKind.Keyword when value.Keyword == CssKeywords.Larger => parentFontSize * SizeStep,
            CssValueKind.Keyword => AbsoluteSize(value.Keyword) * context.Zoom,
            _ => parentFontSize,
        };

        /// <summary>A math function's value, its relative lengths resolved against <paramref name="emBase"/> and the context.</summary>
        private static CalcResult? Evaluate(CssValue value, ValueContext context, float emBase)
            => ((CalcNode)value.Data).Evaluate(new CalcBasis(emBase, context.RootFontSize, context.ViewportWidth, context.ViewportHeight, context.Zoom, context.Units));

        /// <remarks>currentcolor stays a keyword (CSS Color 4 §6.4: it computes to itself), resolved against color where it is used.</remarks>
        public static CssValue Compute(CssProperty property, CssValue value, ValueContext context, ComputedStyle parent)
        {
            bool evaluated = value.Kind == CssValueKind.Calc;
            if (evaluated)
                value = Evaluate(value, context, context.FontSize) is { } result ? CssValue.Of(result) : CssValue.Length(0, CssUnit.Px);
            switch (value.Kind)
            {
                case CssValueKind.Length when !evaluated:
                    value = CssValue.Length(Pixels(value, context, context.FontSize), CssUnit.Px);
                    break;
                case CssValueKind.Sum when !evaluated && context.Zoom != 1:
                    value = CssValue.Sum(value.Number * context.Zoom, value.Percent);
                    break;
                case CssValueKind.LinearGradient:
                case CssValueKind.Transform:
                case CssValueKind.List when property is CssProperty.TransformOrigin or CssProperty.ObjectPosition or CssProperty.BackgroundPositionX
                    or CssProperty.BackgroundPositionY or CssProperty.BackgroundSize or CssProperty.StrokeDasharray:
                case CssValueKind.Shadow:
                    return Absolute(value, context);
                case CssValueKind.List when property == CssProperty.BackgroundImage:
                    return Layers(value, context);
                case CssValueKind.List when property is CssProperty.GridTemplateColumns or CssProperty.GridTemplateRows
                    or CssProperty.GridAutoColumns or CssProperty.GridAutoRows:
                    return Tracks(value, context);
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
                    return CssValue.Length(BorderWidth(value, context.Zoom), CssUnit.Px);
                case CssProperty.TextAlign when value.Keyword is CssKeywords.WebkitMatchParent or CssKeywords.MatchParent or CssKeywords.InternalCenter:
                    return CssValue.FromKeyword(TextAlign(value.Keyword, parent?[CssProperty.TextAlign].Keyword ?? CssKeywords.Start));
            }
            return value;
        }

        /// <summary>
        /// A transform's, an origin's, a shadow's or a gradient's lengths in px: the value itself when it has none to resolve, so a restyle
        /// shares the declared or substituted object (Tech-Debt S63, Performance-Plan.md P19); at a ratio, the one zoomed
        /// object kept for it when only the zoom changes it (<see cref="ZoomedValues"/>). Computed values are never written into.
        /// </summary>
        private static CssValue Absolute(CssValue value, ValueContext context)
        {
            if (context.Zoom == 1 || context.Zoomed == null || !ZoomedOnly(value, context.Zoom))
                return Resolve(value, context);
            if (!context.Zoomed.TryGet(value.Data, context.Zoom, out CssValue zoomed))
                context.Zoomed.Add(value.Data, zoomed = Resolve(value, context));
            return zoomed;
        }

        /// <summary>
        /// Background image layers with their gradients' stops resolved: the list itself when none changes, else one list
        /// kept per declared list when only the zoom changes it, as <see cref="Absolute"/> keeps a gradient.
        /// </summary>
        private static CssValue Layers(CssValue value, ValueContext context)
        {
            CssValue[] items = ((ValueList)value.Data).Items;
            bool zoomedOnly = context.Zoom != 1 && context.Zoomed != null;
            foreach (CssValue item in items)
                zoomedOnly &= item.Kind != CssValueKind.LinearGradient || !Array.Exists(((LinearGradient)item.Data).Stops, s => IsRelative(s.Position, 1));
            if (zoomedOnly && context.Zoomed.TryGet(value.Data, context.Zoom, out CssValue zoomed))
                return zoomed;
            CssValue[] resolved = null;
            for (int i = 0; i < items.Length; i++)
            {
                if (items[i].Kind != CssValueKind.LinearGradient)
                    continue;
                CssValue layer = Absolute(items[i], context);
                if (!ReferenceEquals(layer.Data, items[i].Data))
                    (resolved ??= (CssValue[])items.Clone())[i] = layer;
            }
            CssValue result = resolved == null ? value : CssValue.List(new ValueList(resolved));
            if (zoomedOnly)
                context.Zoomed.Add(value.Data, result);
            return result;
        }

        /// <summary>A grid track list's lengths in px, its functions' too: the list itself when it holds none to resolve (Web-Pages-Plan.md WE16).</summary>
        private static CssValue Tracks(CssValue value, ValueContext context)
        {
            CssValue[] items = ((ValueList)value.Data).Items;
            CssValue[] resolved = null;
            for (int i = 0; i < items.Length; i++)
            {
                CssValue item = items[i];
                CssValue computed = item.Kind switch
                {
                    CssValueKind.Length => CssValue.Length(Pixels(item, context, context.FontSize), CssUnit.Px),
                    CssValueKind.Sum when context.Zoom != 1 => CssValue.Sum(item.Number * context.Zoom, item.Percent),
                    CssValueKind.Calc => Evaluate(item, context, context.FontSize) is { } result ? CssValue.Of(result) : CssValue.Length(0, CssUnit.Px),
                    CssValueKind.List => Tracks(item, context),
                    _ => item,
                };
                if (!computed.Equals(item))
                    (resolved ??= (CssValue[])items.Clone())[i] = computed;
            }
            return resolved == null ? value : CssValue.List(new ValueList(resolved));
        }

        /// <summary>Whether the zoom changes the value and nothing else of the context does: its lengths are px, and it has one.</summary>
        private static bool ZoomedOnly(CssValue value, float zoom)
        {
            if (value.Kind == CssValueKind.Transform)
            {
                bool zoomed = false;
                foreach (TransformFunction function in ((TransformList)value.Data).Functions)
                {
                    if (AnyRelative(function.Arguments, 1))
                        return false;
                    zoomed |= function.Kind == TransformKind.Matrix || AnyRelative(function.Arguments, zoom);
                }
                return zoomed;
            }
            if (value.Kind == CssValueKind.Shadow)
            {
                bool zoomed = false;
                foreach (BoxShadow shadow in ((ShadowList)value.Data).Shadows)
                {
                    if (IsRelative(shadow.OffsetX, 1) || IsRelative(shadow.OffsetY, 1) || IsRelative(shadow.Blur, 1) || IsRelative(shadow.Spread, 1))
                        return false;
                    zoomed |= IsRelative(shadow.OffsetX, zoom) || IsRelative(shadow.OffsetY, zoom) || IsRelative(shadow.Blur, zoom) || IsRelative(shadow.Spread, zoom);
                }
                return zoomed;
            }
            if (value.Kind == CssValueKind.LinearGradient)
            {
                bool zoomed = false;
                foreach (ColorStop stop in ((LinearGradient)value.Data).Stops)
                {
                    if (IsRelative(stop.Position, 1))
                        return false;
                    zoomed |= IsRelative(stop.Position, zoom);
                }
                return zoomed;
            }
            CssValue[] items = ((ValueList)value.Data).Items;
            return !AnyRelative(items, 1) && AnyRelative(items, zoom);
        }

        private static CssValue Resolve(CssValue value, ValueContext context)
        {
            if (value.Kind == CssValueKind.Transform)
            {
                TransformFunction[] functions = ((TransformList)value.Data).Functions;
                TransformFunction[] resolved = null;
                for (int f = 0; f < functions.Length; f++)
                {
                    bool zoomsMatrix = functions[f].Kind == TransformKind.Matrix && context.Zoom != 1;
                    if (!zoomsMatrix && !AnyRelative(functions[f].Arguments, context.Zoom))
                        continue;
                    resolved ??= (TransformFunction[])functions.Clone();
                    resolved[f] = functions[f] with { Arguments = zoomsMatrix ? MatrixTranslation(functions[f].Arguments, context.Zoom) : Lengths(functions[f].Arguments, context) };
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
                    float zoom = context.Zoom;
                    if (!IsRelative(shadow.OffsetX, zoom) && !IsRelative(shadow.OffsetY, zoom) && !IsRelative(shadow.Blur, zoom) && !IsRelative(shadow.Spread, zoom))
                        continue;
                    resolved ??= (BoxShadow[])shadows.Clone();
                    resolved[s] = shadow with { OffsetX = Length(shadow.OffsetX, context), OffsetY = Length(shadow.OffsetY, context), Blur = Length(shadow.Blur, context), Spread = Length(shadow.Spread, context) };
                }
                return resolved == null ? value : CssValue.Shadows(new ShadowList(resolved));
            }
            if (value.Kind == CssValueKind.LinearGradient)
            {
                var gradient = (LinearGradient)value.Data;
                ColorStop[] resolved = null;
                for (int s = 0; s < gradient.Stops.Length; s++)
                {
                    ColorStop stop = gradient.Stops[s];
                    if (!IsRelative(stop.Position, context.Zoom))
                        continue;
                    resolved ??= (ColorStop[])gradient.Stops.Clone();
                    resolved[s] = stop with { Position = Length(stop.Position, context) };
                }
                return resolved == null ? value : CssValue.Gradient(gradient with { Stops = resolved });
            }
            CssValue[] items = ((ValueList)value.Data).Items;
            return AnyRelative(items, context.Zoom) ? CssValue.List(new ValueList(Lengths(items, context))) : value;
        }

        /// <summary>What <see cref="Length"/> changes: a math function, a length in a unit other than px, or any length or sum under a zoom.</summary>
        private static bool IsRelative(CssValue value, float zoom)
            => value.Kind == CssValueKind.Calc || (value.Kind == CssValueKind.Length && (value.Unit != CssUnit.Px || zoom != 1))
               || (value.Kind == CssValueKind.Sum && zoom != 1);

        private static bool AnyRelative(CssValue[] values, float zoom)
        {
            foreach (CssValue value in values)
            {
                if (IsRelative(value, zoom))
                    return true;
            }
            return false;
        }

        /// <summary>matrix()'s arguments with its translation (e, f: numbers that are px) zoomed.</summary>
        private static CssValue[] MatrixTranslation(CssValue[] arguments, float zoom)
        {
            var zoomed = (CssValue[])arguments.Clone();
            zoomed[4] = CssValue.FromNumber(arguments[4].Number * zoom);
            zoomed[5] = CssValue.FromNumber(arguments[5].Number * zoom);
            return zoomed;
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
            CssValueKind.Sum => CssValue.Sum(value.Number * context.Zoom, value.Percent),
            _ => value,
        };

        /// <summary>
        /// match-parent: the parent's text-align, start and end made physical (left to right only, Design.md §1); Chromium's
        /// -internal-center (th): center under a parent left at start, else the parent's (HTML §15.3.8).
        /// </summary>
        private static int TextAlign(int keyword, int parent) => keyword == CssKeywords.InternalCenter
            ? parent == CssKeywords.Start ? CssKeywords.Center : parent
            : parent switch { CssKeywords.Start => CssKeywords.Left, CssKeywords.End => CssKeywords.Right, _ => parent };

        /// <summary>bolder and lighter step from the parent's weight (CSS Fonts §2.2's table).</summary>
        internal static float Weight(CssValue value, float parent)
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

        /// <summary>
        /// thin, medium, thick as 1, 3, 5 px; a width between 0 and 1 device px is 1, a larger one floored to whole device
        /// pixels (CSS Values 4 §6.1). <paramref name="value"/>, a length, is already zoomed; a keyword is zoomed here.
        /// </summary>
        private static float BorderWidth(CssValue value, float zoom)
        {
            float width = value.Kind == CssValueKind.Keyword ? (value.Keyword == CssKeywords.Thin ? 1 : value.Keyword == CssKeywords.Thick ? 5 : 3) * zoom : value.Number;
            return width <= 0 ? 0 : width < 1 ? 1 : MathF.Floor(width);
        }


        /// <summary>The adjustments that look at several properties at once, in the groups <paramref name="groups"/> says were computed.</summary>
        /// <param name="flexItem">Whether the box's parent box is a flex container: the element's box parent, through <c>display: contents</c>.</param>
        public static void Adjust(CssValue[] computed, bool flexItem, bool isRoot, int groups)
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

            // A float (CSS 2.2 §9.7): none for an absolutely positioned box and the root; the logical sides as the physical ones.
            int position = computed[(int)CssProperty.Position].Keyword;
            if (isRoot || position is CssKeywords.Absolute or CssKeywords.Fixed)
                computed[(int)CssProperty.Float] = CssValue.FromKeyword(CssKeywords.None);
            else if (computed[(int)CssProperty.Float].Keyword is CssKeywords.InlineStart or CssKeywords.InlineEnd)
                computed[(int)CssProperty.Float] = CssValue.FromKeyword(computed[(int)CssProperty.Float].Keyword == CssKeywords.InlineStart ? CssKeywords.Left : CssKeywords.Right);
            if (computed[(int)CssProperty.Clear].Keyword is CssKeywords.InlineStart or CssKeywords.InlineEnd)
                computed[(int)CssProperty.Clear] = CssValue.FromKeyword(computed[(int)CssProperty.Clear].Keyword == CssKeywords.InlineStart ? CssKeywords.Left : CssKeywords.Right);
            bool floated = computed[(int)CssProperty.Float].Keyword != CssKeywords.None;

            // Blockification (CSS Display §2.7): the root, absolutely positioned boxes, floats and flex items; a table's parts become blocks.
            if (isRoot || position is CssKeywords.Absolute or CssKeywords.Fixed || flexItem || floated)
            {
                int display = computed[(int)CssProperty.Display].Keyword;
                int blockified = display switch
                {
                    CssKeywords.Inline or CssKeywords.InlineBlock => CssKeywords.Block,
                    CssKeywords.InlineFlex => CssKeywords.Flex,
                    CssKeywords.InlineTable => CssKeywords.Table,
                    CssKeywords.Contents when isRoot => CssKeywords.Block,
                    CssKeywords.TableRowGroup or CssKeywords.TableHeaderGroup or CssKeywords.TableFooterGroup or CssKeywords.TableRow
                        or CssKeywords.TableCell or CssKeywords.TableColumn or CssKeywords.TableColumnGroup or CssKeywords.TableCaption => CssKeywords.Block,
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
