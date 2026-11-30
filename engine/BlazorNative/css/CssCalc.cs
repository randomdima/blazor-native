using System;

namespace BlazorNative.Css
{
    public enum CalcOp : byte
    {
        /// <summary>A number, a length (with its unit) or a percentage: <see cref="CalcNode.Leaf"/>.</summary>
        Value,
        Add,
        Subtract,
        Multiply,
        Divide,
        Min,
        Max,

        /// <summary><c>clamp(min, value, max)</c>: the value, but no less than min and no more than max.</summary>
        Clamp,
    }

    /// <summary>
    /// A math function's expression (CSS Values 4 §10: <c>calc()</c>, <c>min()</c>, <c>max()</c>, <c>clamp()</c>), kept
    /// when it holds relative lengths (em, rem, vw, vh) that only the computed-value step can resolve.
    /// </summary>
    public sealed record CalcNode(CalcOp Op, CssValue Leaf, CalcNode[] Arguments)
    {
        public bool Equals(CalcNode other)
            => other != null && Op == other.Op && Leaf.Equals(other.Leaf)
               && (Arguments == other.Arguments || (Arguments != null && other.Arguments != null && Arguments.AsSpan().SequenceEqual(other.Arguments)));

        public override int GetHashCode() => HashCode.Combine(Op, Leaf);

        /// <summary>Whether a relative length (em, rem, vw, vh) is in it: then it waits for the computed-value step.</summary>
        public bool HasRelativeLengths
        {
            get
            {
                if (Op == CalcOp.Value)
                    return Leaf.Kind == CssValueKind.Length && Leaf.Unit != CssUnit.Px;
                foreach (CalcNode argument in Arguments)
                {
                    if (argument.HasRelativeLengths)
                        return true;
                }
                return false;
            }
        }

        /// <summary>Whether a percentage is compared by min(), max() or clamp(): what the computed value cannot fold.</summary>
        public bool ComparesPercentages => Compares(false);

        private bool Compares(bool inside)
        {
            if (Op == CalcOp.Value)
                return inside && Leaf.Kind == CssValueKind.Percentage;
            bool comparing = inside || Op is CalcOp.Min or CalcOp.Max or CalcOp.Clamp;
            foreach (CalcNode argument in Arguments)
            {
                if (argument.Compares(comparing))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The expression's value: a number, or px plus a percentage; lengths resolved by <paramref name="pixels"/> (relative
        /// units to px). Null when its types do not fit together (a length times a length, a division by a length, a sum
        /// of a number and a length) or a percentage would have to be compared.
        /// </summary>
        public CalcResult? Evaluate(Func<CssValue, float> pixels)
        {
            switch (Op)
            {
                case CalcOp.Value:
                    return Leaf.Kind switch
                    {
                        CssValueKind.Number => new CalcResult(true, Leaf.Number, 0),
                        CssValueKind.Percentage => new CalcResult(false, 0, Leaf.Number),
                        CssValueKind.Length => new CalcResult(false, pixels(Leaf), 0),
                        _ => null,
                    };
                case CalcOp.Add or CalcOp.Subtract:
                {
                    if (Arguments[0].Evaluate(pixels) is not { } a || Arguments[1].Evaluate(pixels) is not { } b || a.IsNumber != b.IsNumber)
                        return null;
                    float sign = Op == CalcOp.Add ? 1 : -1;
                    return new CalcResult(a.IsNumber, a.Value + sign * b.Value, a.Percent + sign * b.Percent);
                }
                case CalcOp.Multiply:
                {
                    if (Arguments[0].Evaluate(pixels) is not { } a || Arguments[1].Evaluate(pixels) is not { } b || (!a.IsNumber && !b.IsNumber))
                        return null;
                    (CalcResult number, CalcResult other) = a.IsNumber ? (a, b) : (b, a);
                    return new CalcResult(other.IsNumber, other.Value * number.Value, other.Percent * number.Value);
                }
                case CalcOp.Divide:
                {
                    if (Arguments[0].Evaluate(pixels) is not { } a || Arguments[1].Evaluate(pixels) is not { IsNumber: true } b || b.Value == 0)
                        return null;
                    return new CalcResult(a.IsNumber, a.Value / b.Value, a.Percent / b.Value);
                }
                default:
                {
                    var values = new CalcResult[Arguments.Length];
                    for (int i = 0; i < values.Length; i++)
                    {
                        if (Arguments[i].Evaluate(pixels) is not { } value || value.Percent != 0 || value.IsNumber != (i == 0 ? value.IsNumber : values[0].IsNumber))
                            return null;
                        values[i] = value;
                    }
                    float result = Op switch
                    {
                        CalcOp.Min => Fold(values, MathF.Min),
                        CalcOp.Max => Fold(values, MathF.Max),
                        _ => MathF.Max(values[0].Value, MathF.Min(values[1].Value, values[2].Value)),
                    };
                    return new CalcResult(values[0].IsNumber, result, 0);
                }
            }

            static float Fold(CalcResult[] values, Func<float, float, float> pick)
            {
                float result = values[0].Value;
                for (int i = 1; i < values.Length; i++)
                    result = pick(result, values[i].Value);
                return result;
            }
        }
    }

    /// <summary>What a math function comes to: a number (<see cref="IsNumber"/>, in <see cref="Value"/>), or <see cref="Value"/> px plus <see cref="Percent"/>%.</summary>
    public readonly record struct CalcResult(bool IsNumber, float Value, float Percent);
}
