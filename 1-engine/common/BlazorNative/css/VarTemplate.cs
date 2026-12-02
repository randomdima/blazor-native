using System;
using System.Collections.Generic;
using System.Globalization;

namespace BlazorNative.Css
{
    /// <summary>A var() of a template: the custom property's atom, and its fallback's text, trimmed (null without one).</summary>
    internal readonly record struct VarSlot(int Name, string Fallback);

    /// <summary>A math function holding var() slots: its expression, what it must come to where it stands, and whether it has a percentage.</summary>
    internal readonly record struct MathHole(CalcNode Node, CssValueParser.MathType Type, bool HasPercentages);

    /// <summary>
    /// A declared value whose every var() sits inside a math function, compiled once (Performance-Plan.md P19): the value
    /// parsed with those functions kept as holes, evaluated per element from its custom properties' values as numbers, px
    /// lengths and angles, without text. Where it evaluates, it gives what substituting the text and parsing it gives;
    /// StyleEngine keeps that text path for everything else.
    /// </summary>
    /// <remarks>
    /// A hole may stand as the whole value, as a transform function's argument, or as a list's item (transform-origin);
    /// elsewhere (shadows, gradients, colours) the value does not compile. Immutable, so one template serves every engine
    /// and element.
    /// </remarks>
    internal sealed class VarTemplate
    {
        /// <summary>What a value that does not compile holds, so that it is tried once.</summary>
        public static readonly VarTemplate None = new VarTemplate(default, default, [], []);

        private readonly CssValue _shape;
        private readonly PlacedHole[] _holes;

        /// <summary>A hole and where it stands: a transform's function and argument, a list's item (<see cref="Function"/> -1), or the whole value (both -1).</summary>
        private readonly record struct PlacedHole(MathHole Hole, int Function, int Argument);

        private VarTemplate(CssProperty property, CssValue shape, PlacedHole[] holes, VarSlot[] slots)
        {
            Property = property;
            _shape = shape;
            _holes = holes;
            Slots = slots;
        }

        public CssProperty Property { get; }

        /// <summary>The var()s, each name and fallback once; a hole's expression reads slot i as <see cref="CalcOp.Var"/> i.</summary>
        public VarSlot[] Slots { get; }

        public int HoleCount => _holes.Length;

        /// <summary>The longhand's value compiled, or <see cref="None"/>.</summary>
        public static VarTemplate Compile(CssProperty property, UnresolvedValue unresolved, AtomTable atoms)
        {
            string text = unresolved.Text;
            // The text path finds var()s and their parentheses in the text itself, where a comment, a string or an escape
            // could hide some or add some that the tokens do not have.
            if (unresolved.Shorthand >= 0 || text.AsSpan().IndexOfAny('"', '\'', '\\') >= 0 || text.Contains("/*", StringComparison.Ordinal)
                || !VarsInMath(text))
                return None;
            (CssSyntax syntax, CssDeclarationSyntax[] declarations) = CssSyntax.ParseDeclarations(CssProperties.Name(property) + ": " + text, "(var)", new Diagnostics());
            if (declarations.Length != 1 || declarations[0].Important)
                return None;
            var slots = new List<VarSlot>();
            var holes = new List<MathHole>();
            if (!new CssValueParser(syntax, atoms).ParseTemplate(property, declarations[0].ValueStart, declarations[0].ValueEnd, slots, holes, out CssValue shape))
                return None;
            var placed = new List<PlacedHole>();
            int vars = 0;
            bool reachable = shape.Kind switch
            {
                CssValueKind.Calc => Place(shape, -1, -1),
                CssValueKind.Transform => PlaceArguments((TransformList)shape.Data),
                CssValueKind.List => PlaceItems((ValueList)shape.Data),
                _ => false,
            };
            // Every var() of the text in a hole found: none is left in a place the walk does not rebuild.
            if (!reachable || placed.Count == 0 || vars != Occurrences(text, "var("))
                return None;
            return new VarTemplate(property, shape, placed.ToArray(), slots.ToArray());

            bool PlaceArguments(TransformList list)
            {
                for (int f = 0; f < list.Functions.Length; f++)
                {
                    CssValue[] arguments = list.Functions[f].Arguments;
                    for (int a = 0; a < arguments.Length; a++)
                    {
                        if (arguments[a].Kind == CssValueKind.Calc && !Place(arguments[a], f, a))
                            return false;
                    }
                }
                return true;
            }

            bool PlaceItems(ValueList list)
            {
                for (int k = 0; k < list.Items.Length; k++)
                {
                    if (list.Items[k].Kind == CssValueKind.Calc && !Place(list.Items[k], -1, k))
                        return false;
                }
                return true;
            }

            bool Place(CssValue leaf, int function, int argument)
            {
                var node = (CalcNode)leaf.Data;
                int index = holes.FindIndex(h => ReferenceEquals(h.Node, node));
                if (index < 0)
                    return node.VarCount == 0;          // an expression of relative lengths, computed later as declared
                placed.Add(new PlacedHole(holes[index], function, argument));
                vars += node.VarCount;
                return true;
            }
        }

        /// <summary>
        /// Whether every var( in the text is inside a math function's parentheses: what decides most values without a parse
        /// (a lone <c>color: var(--accent)</c>, a style attribute's of its own), which each element would otherwise pay once.
        /// </summary>
        private static bool VarsInMath(string text)
        {
            Span<bool> math = stackalloc bool[32];         // whether each open parenthesis is in a math function
            int depth = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == ')')
                {
                    depth = Math.Max(depth - 1, 0);
                    continue;
                }
                if (text[i] != '(')
                    continue;
                int start = i;
                while (start > 0 && (char.IsAsciiLetterOrDigit(text[start - 1]) || text[start - 1] is '-' or '_'))
                    start--;
                ReadOnlySpan<char> name = text.AsSpan(start, i - start);
                bool inMath = depth > 0 && math[depth - 1];
                if (name.Equals("var", StringComparison.OrdinalIgnoreCase) && !inMath)
                    return false;
                if (depth == math.Length)
                    return false;
                math[depth++] = inMath || CssValueParser.MathOp(name) != null;
            }
            return true;
        }

        private static int Occurrences(string text, string part)
        {
            int count = 0;
            for (int at = text.IndexOf(part, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.OrdinalIgnoreCase))
                count++;
            return count;
        }

        /// <summary>
        /// A custom property's text that is one number, px length or angle, as the tokenizer reads it there (CSS Syntax
        /// §4.3.12) and as a math function takes it; false for anything else, a percentage or a relative length included.
        /// </summary>
        public static bool ReadNumber(ReadOnlySpan<char> text, out CalcResult value)
        {
            value = default;
            text = text.Trim(" \t\n\r\f");
            int i = 0;
            if (i < text.Length && text[i] is '+' or '-')
                i++;
            int digits = i;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
                i++;
            bool any = i > digits;
            if (i + 1 < text.Length && text[i] == '.' && char.IsAsciiDigit(text[i + 1]))
            {
                i += 2;
                any = true;
                while (i < text.Length && char.IsAsciiDigit(text[i]))
                    i++;
            }
            if (!any)
                return false;
            if (i + 1 < text.Length && text[i] is 'e' or 'E' && (char.IsAsciiDigit(text[i + 1]) || (text[i + 1] is '+' or '-' && i + 2 < text.Length && char.IsAsciiDigit(text[i + 2]))))
            {
                i += char.IsAsciiDigit(text[i + 1]) ? 2 : 3;
                while (i < text.Length && char.IsAsciiDigit(text[i]))
                    i++;
            }
            double number = double.Parse(text[..i], NumberStyles.Float, CultureInfo.InvariantCulture);
            ReadOnlySpan<char> unit = text[i..];
            if (unit.IsEmpty)
                value = new CalcResult(CalcType.Number, (float)number, 0);
            else if (unit.Equals("px", StringComparison.OrdinalIgnoreCase))
                value = new CalcResult(CalcType.Length, (float)number, 0);
            else if (CssValueParser.DegreesPer(unit) is var degrees && !double.IsNaN(degrees))
                value = new CalcResult(CalcType.Angle, (float)(number * degrees), 0);
            else
                return false;
            return true;
        }

        /// <summary>
        /// The value for slot values <paramref name="slots"/>; unset, invalid at computed-value time, where a hole does not come
        /// to its type, as the text's parse would fail. <paramref name="present"/>, the element's value now, is returned when
        /// equal, so a value that did not change allocates nothing.
        /// </summary>
        /// <param name="scratch">Room for <see cref="HoleCount"/> values.</param>
        public CssValue Evaluate(CalcResult[] slots, CssValue[] scratch, CssValue present)
        {
            for (int h = 0; h < _holes.Length; h++)
            {
                MathHole hole = _holes[h].Hole;
                if (hole.Node.Evaluate(CalcBasis.Ones, slots) is not { } result || !CssValueParser.Fits(hole.Type, result, hole.HasPercentages))
                    return CssValue.Unset;
                scratch[h] = CssValue.Of(result);
            }
            return _shape.Kind switch
            {
                CssValueKind.Transform => Transform(scratch, present),
                CssValueKind.List => List(scratch, present),
                _ => scratch[0],
            };
        }

        private CssValue Transform(CssValue[] scratch, CssValue present)
        {
            TransformFunction[] shape = ((TransformList)_shape.Data).Functions;
            if (present.Kind == CssValueKind.Transform && SameTransform(((TransformList)present.Data).Functions, shape, scratch))
                return present;
            var functions = (TransformFunction[])shape.Clone();
            for (int h = 0; h < _holes.Length; h++)
            {
                int f = _holes[h].Function;
                if (ReferenceEquals(functions[f], shape[f]))
                    functions[f] = new TransformFunction(shape[f].Kind, (CssValue[])shape[f].Arguments.Clone());
                functions[f].Arguments[_holes[h].Argument] = scratch[h];
            }
            return CssValue.Transform(new TransformList(functions));
        }

        private bool SameTransform(TransformFunction[] present, TransformFunction[] shape, CssValue[] scratch)
        {
            if (present.Length != shape.Length)
                return false;
            for (int f = 0; f < shape.Length; f++)
            {
                if (present[f].Kind != shape[f].Kind || present[f].Arguments.Length != shape[f].Arguments.Length)
                    return false;
                for (int a = 0; a < shape[f].Arguments.Length; a++)
                {
                    if (!IsHole(f, a) && !shape[f].Arguments[a].Equals(present[f].Arguments[a]))
                        return false;
                }
            }
            for (int h = 0; h < _holes.Length; h++)
            {
                if (!scratch[h].Equals(present[_holes[h].Function].Arguments[_holes[h].Argument]))
                    return false;
            }
            return true;
        }

        private CssValue List(CssValue[] scratch, CssValue present)
        {
            CssValue[] shape = ((ValueList)_shape.Data).Items;
            if (present.Kind == CssValueKind.List && SameItems(((ValueList)present.Data).Items, shape, scratch))
                return present;
            var items = (CssValue[])shape.Clone();
            for (int h = 0; h < _holes.Length; h++)
                items[_holes[h].Argument] = scratch[h];
            return CssValue.List(new ValueList(items));
        }

        private bool SameItems(CssValue[] present, CssValue[] shape, CssValue[] scratch)
        {
            if (present.Length != shape.Length)
                return false;
            for (int k = 0; k < shape.Length; k++)
            {
                if (!IsHole(-1, k) && !shape[k].Equals(present[k]))
                    return false;
            }
            for (int h = 0; h < _holes.Length; h++)
            {
                if (!scratch[h].Equals(present[_holes[h].Argument]))
                    return false;
            }
            return true;
        }

        private bool IsHole(int function, int argument)
        {
            foreach (PlacedHole hole in _holes)
            {
                if (hole.Function == function && hole.Argument == argument)
                    return true;
            }
            return false;
        }
    }
}
