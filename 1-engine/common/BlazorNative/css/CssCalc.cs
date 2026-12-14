using System;

namespace BlazorNative.Css
{
    public enum CalcOp : byte
    {
        /// <summary>A number, a length (with its unit) or a percentage: <see cref="CalcNode.Leaf"/>.</summary>
        Value,

        /// <summary>An angle: <see cref="CalcNode.Leaf"/>'s number in degrees.</summary>
        Angle,

        /// <summary>A var() of a compiled declaration (<see cref="VarTemplate"/>): the slot whose index is <see cref="CalcNode.Leaf"/>'s number.</summary>
        Var,

        Add,
        Subtract,
        Multiply,
        Divide,
        Min,
        Max,

        /// <summary><c>clamp(min, value, max)</c>: the value, but no less than min and no more than max.</summary>
        Clamp,

        /// <summary><c>sin()</c>, <c>cos()</c>, <c>tan()</c> of an angle or a number of radians: a number (CSS Values 4 §10.4).</summary>
        Sin,
        Cos,
        Tan,

        /// <summary><c>asin()</c>, <c>acos()</c>, <c>atan()</c> of a number: an angle.</summary>
        Asin,
        Acos,
        Atan,

        /// <summary><c>atan2(y, x)</c> of two values of one type (numbers, lengths or angles): the angle of the point (x, y).</summary>
        Atan2,
    }

    /// <summary>What a math function's value is: a number, a length (px plus a percentage), or an angle in degrees.</summary>
    public enum CalcType : byte
    {
        Number,
        Length,
        Angle,
    }

    /// <summary>
    /// What lengths resolve against: em, rem, vw and vh in px, and the zoom px are multiplied by (the device pixel ratio,
    /// HiDPI-Plan.md §3.1 C). The bases are already zoomed, so relative units are not multiplied again.
    /// </summary>
    public readonly record struct CalcBasis(float Em, float Rem, float ViewportWidth, float ViewportHeight, float Zoom = 1, FontUnits Units = null)
    {
        /// <summary>Every relative unit one px: for an expression's type, or the value of one without relative lengths.</summary>
        public static readonly CalcBasis Ones = new CalcBasis(1, 1, 100, 100);

        public float Pixels(CssValue length) => length.Unit switch
        {
            CssUnit.Em => length.Number * Em,
            CssUnit.Rem => length.Number * Rem,
            CssUnit.Vw => length.Number * ViewportWidth / 100,
            CssUnit.Vh => length.Number * ViewportHeight / 100,
            CssUnit.Ch => length.Number * (Units?.Ch ?? Em / 2),
            CssUnit.Ex => length.Number * (Units?.Ex ?? Em / 2),
            _ => length.Number * Zoom,
        };
    }

    /// <summary>
    /// A math function's expression (CSS Values 4 §10: <c>calc()</c>, <c>min()</c>, <c>max()</c>, <c>clamp()</c> and the
    /// trigonometric functions), kept when it holds relative lengths (em, rem, vw, vh) that only the computed-value step can resolve.
    /// </summary>
    public sealed record CalcNode(CalcOp Op, CssValue Leaf, CalcNode[] Arguments)
    {
        public bool Equals(CalcNode other)
            => other != null && Op == other.Op && Leaf.Equals(other.Leaf)
               && (Arguments == other.Arguments || (Arguments != null && other.Arguments != null && Arguments.AsSpan().SequenceEqual(other.Arguments)));

        public override int GetHashCode() => HashCode.Combine(Op, Leaf);

        public bool IsLeaf => Op is CalcOp.Value or CalcOp.Angle or CalcOp.Var;

        /// <summary>The var() slots in it, each use counted.</summary>
        internal int VarCount
        {
            get
            {
                if (IsLeaf)
                    return Op == CalcOp.Var ? 1 : 0;
                int count = 0;
                foreach (CalcNode argument in Arguments)
                    count += argument.VarCount;
                return count;
            }
        }

        /// <summary>Whether a relative length (em, rem, vw, vh) is in it: then it waits for the computed-value step.</summary>
        public bool HasRelativeLengths
        {
            get
            {
                if (IsLeaf)
                    return Leaf.Kind == CssValueKind.Length && Leaf.Unit != CssUnit.Px;
                foreach (CalcNode argument in Arguments)
                {
                    if (argument.HasRelativeLengths)
                        return true;
                }
                return false;
            }
        }

        public bool HasPercentages => IsLeaf ? Leaf.Kind == CssValueKind.Percentage : Array.Exists(Arguments, a => a.HasPercentages);

        /// <summary>Whether a percentage is compared by min(), max() or clamp(): what the computed value cannot fold.</summary>
        public bool ComparesPercentages => Compares(false);

        private bool Compares(bool inside)
        {
            if (IsLeaf)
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
        /// The expression's value: a number, px plus a percentage, or an angle; lengths resolved against
        /// <paramref name="basis"/>, a NaN taken as 0 (CSS Values 4 §10.9). Null when its types do not fit together (a length
        /// times a length, a division by a length, a sum of a number and a length, sin() of a length, atan2() of two types)
        /// or a percentage would have to be compared.
        /// </summary>
        public CalcResult? Evaluate(in CalcBasis basis) => Evaluate(basis, null);

        /// <summary>The value with each var() slot <c>i</c> taken as <paramref name="slots"/>[i], as if its text stood there.</summary>
        internal CalcResult? Evaluate(in CalcBasis basis, CalcResult[] slots)
        {
            if (Compute(basis, slots) is not { } result)
                return null;
            return float.IsNaN(result.Value) ? result with { Value = 0 } : result;
        }

        /// <summary>The value without NaN taken as 0, which only the outermost function does: an operand's value as it enters its parent.</summary>
        internal CalcResult? Compute(in CalcBasis basis, CalcResult[] slots)
        {
            switch (Op)
            {
                case CalcOp.Value:
                    return Leaf.Kind switch
                    {
                        CssValueKind.Number => new CalcResult(CalcType.Number, Leaf.Number, 0),
                        CssValueKind.Percentage => new CalcResult(CalcType.Length, 0, Leaf.Number),
                        CssValueKind.Length => new CalcResult(CalcType.Length, basis.Pixels(Leaf), 0),
                        _ => null,
                    };
                case CalcOp.Angle:
                    return new CalcResult(CalcType.Angle, Leaf.Number, 0);
                case CalcOp.Var:
                    return slots?[(int)Leaf.Number];
                case CalcOp.Add or CalcOp.Subtract:
                {
                    if (Arguments[0].Compute(basis, slots) is not { } a || Arguments[1].Compute(basis, slots) is not { } b || a.Type != b.Type)
                        return null;
                    float sign = Op == CalcOp.Add ? 1 : -1;
                    return new CalcResult(a.Type, a.Value + sign * b.Value, a.Percent + sign * b.Percent);
                }
                case CalcOp.Multiply:
                {
                    if (Arguments[0].Compute(basis, slots) is not { } a || Arguments[1].Compute(basis, slots) is not { } b || (!a.IsNumber && !b.IsNumber))
                        return null;
                    (CalcResult number, CalcResult other) = a.IsNumber ? (a, b) : (b, a);
                    return new CalcResult(other.Type, other.Value * number.Value, other.Percent * number.Value);
                }
                case CalcOp.Divide:
                {
                    if (Arguments[0].Compute(basis, slots) is not { } a || Arguments[1].Compute(basis, slots) is not { IsNumber: true } b || b.Value == 0)
                        return null;
                    return new CalcResult(a.Type, a.Value / b.Value, a.Percent / b.Value);
                }
                case CalcOp.Min or CalcOp.Max:
                {
                    if (Arguments[0].Compute(basis, slots) is not { Percent: 0 } first)
                        return null;
                    float result = first.Value;
                    for (int i = 1; i < Arguments.Length; i++)
                    {
                        if (Arguments[i].Compute(basis, slots) is not { Percent: 0 } value || value.Type != first.Type)
                            return null;
                        result = Op == CalcOp.Min ? MathF.Min(result, value.Value) : MathF.Max(result, value.Value);
                    }
                    return new CalcResult(first.Type, result, 0);
                }
                case CalcOp.Clamp:
                {
                    if (Arguments[0].Compute(basis, slots) is not { Percent: 0 } low || Arguments[1].Compute(basis, slots) is not { Percent: 0 } value
                        || Arguments[2].Compute(basis, slots) is not { Percent: 0 } high || value.Type != low.Type || high.Type != low.Type)
                        return null;
                    return new CalcResult(low.Type, MathF.Max(low.Value, MathF.Min(value.Value, high.Value)), 0);
                }
                case CalcOp.Sin or CalcOp.Cos or CalcOp.Tan:
                {
                    if (Arguments[0].Compute(basis, slots) is not { } a || a.Type == CalcType.Length)
                        return null;
                    double radians = a.Type == CalcType.Angle ? a.Value * (Math.PI / 180) : a.Value;
                    double result = Op == CalcOp.Sin ? Math.Sin(radians) : Op == CalcOp.Cos ? Math.Cos(radians) : Math.Tan(radians);
                    return new CalcResult(CalcType.Number, (float)result, 0);
                }
                case CalcOp.Asin or CalcOp.Acos or CalcOp.Atan:
                {
                    if (Arguments[0].Compute(basis, slots) is not { IsNumber: true } a)
                        return null;
                    double radians = Op == CalcOp.Asin ? Math.Asin(a.Value) : Op == CalcOp.Acos ? Math.Acos(a.Value) : Math.Atan(a.Value);
                    return new CalcResult(CalcType.Angle, (float)(radians * (180 / Math.PI)), 0);
                }
                case CalcOp.Atan2:
                {
                    if (Arguments[0].Compute(basis, slots) is not { Percent: 0 } y || Arguments[1].Compute(basis, slots) is not { Percent: 0 } x || y.Type != x.Type)
                        return null;
                    return new CalcResult(CalcType.Angle, (float)(Math.Atan2(y.Value, x.Value) * (180 / Math.PI)), 0);
                }
                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// What a math function comes to: a number in <see cref="Value"/>, <see cref="Value"/> px plus <see cref="Percent"/>%,
    /// or an angle of <see cref="Value"/> degrees, as <see cref="Type"/> says.
    /// </summary>
    public readonly record struct CalcResult(CalcType Type, float Value, float Percent)
    {
        public bool IsNumber => Type == CalcType.Number;
    }
}
