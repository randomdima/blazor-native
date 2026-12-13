using System;
using System.Collections.Generic;
using BlazorNative.Css;

namespace BlazorNative.Layout
{
    /// <summary>
    /// The floats of one block formatting context (CSS 2.2 §9.5, Web-Pages-Plan.md WE13): their margin boxes in the
    /// coordinates of the context root's border box, in placement order. Placement keeps §9.5.1's rules: a float is no
    /// higher than an earlier one, as far left (or right) as its containing block and the floats beside it allow, and
    /// moved down past floats until it fits or none is beside it.
    /// </summary>
    internal sealed class FloatContext
    {
        private readonly List<(int Left, int Top, int Right, int Bottom, bool IsLeft)> _floats = new List<(int, int, int, int, bool)>();
        private int _lowestTop;

        public int Count => _floats.Count;

        public void Clear()
        {
            _floats.Clear();
            _lowestTop = 0;
        }

        /// <summary>The bottom of the lowest float: what an auto-height context root grows to hold (§10.6.7).</summary>
        public int Bottom
        {
            get
            {
                int bottom = 0;
                foreach (var f in _floats)
                    bottom = Math.Max(bottom, f.Bottom);
                return bottom;
            }
        }

        /// <summary>The bottom of the floats <paramref name="clear"/> (a <c>clear</c> keyword) names; int.MinValue for none.</summary>
        public int ClearY(int clear)
        {
            int y = int.MinValue;
            foreach (var f in _floats)
            {
                if (clear == CssKeywords.Both || (clear == CssKeywords.Left) == f.IsLeft)
                    y = Math.Max(y, f.Bottom);
            }
            return y;
        }

        /// <summary>
        /// The space between the floats beside the band [<paramref name="top"/>, top + <paramref name="height"/>) (one unit
        /// when empty) within [<paramref name="left"/>, <paramref name="right"/>); whether any float is beside it.
        /// </summary>
        public (int Left, int Right, bool Beside) Band(int top, int height, int left, int right)
        {
            int bottom = top + Math.Max(1, height);
            bool beside = false;
            foreach (var f in _floats)
            {
                if (f.Bottom <= top || f.Top >= bottom || f.Right <= f.Left)
                    continue;
                if (f.IsLeft && f.Right > left)
                    (left, beside) = (Math.Min(f.Right, right), true);
                else if (!f.IsLeft && f.Left < right)
                    (right, beside) = (Math.Max(f.Left, left), true);
            }
            return (left, right, beside);
        }

        /// <summary>The nearest float bottom below <paramref name="y"/> among the floats beside it; int.MaxValue for none.</summary>
        public int NextBottom(int y)
        {
            int next = int.MaxValue;
            foreach (var f in _floats)
            {
                if (f.Top <= y && f.Bottom > y)
                    next = Math.Min(next, f.Bottom);
            }
            return next;
        }

        /// <summary>
        /// Places a float whose margin box is <paramref name="width"/> × <paramref name="height"/> in a containing block
        /// spanning [<paramref name="left"/>, <paramref name="right"/>), no higher than <paramref name="top"/>, and returns
        /// its margin box's top-left corner.
        /// </summary>
        public (int X, int Y) Place(bool isLeft, int width, int height, int top, int left, int right)
        {
            top = Math.Max(top, _lowestTop);
            while (true)
            {
                (int l, int r, bool beside) = Band(top, height, left, right);
                if (!beside || r - l >= width)
                {
                    int x = isLeft ? l : r - width;
                    _floats.Add((x, top, x + width, top + height, isLeft));
                    _lowestTop = top;
                    return (x, top);
                }
                int next = NextBottomIn(top, height, left, right);
                if (next == int.MaxValue)
                    next = top + 1;
                top = next;
            }
        }

        /// <summary>The nearest bottom of a float beside the band at <paramref name="top"/> that narrows the containing block.</summary>
        private int NextBottomIn(int top, int height, int left, int right)
        {
            int bottom = top + Math.Max(1, height), next = int.MaxValue;
            foreach (var f in _floats)
            {
                if (f.Bottom > top && f.Top < bottom && f.Left < right && f.Right > left)
                    next = Math.Min(next, f.Bottom);
            }
            return next;
        }

        /// <summary>Moves the floats from <paramref name="from"/> on: those a box placed before its own place was final.</summary>
        public void Shift(int from, int dx, int dy)
        {
            if (dx == 0 && dy == 0)
                return;
            for (int i = from; i < _floats.Count; i++)
            {
                var f = _floats[i];
                _floats[i] = (f.Left + dx, f.Top + dy, f.Right + dx, f.Bottom + dy, f.IsLeft);
            }
            if (from < _floats.Count)
                _lowestTop += dy;
        }

        public static bool IsFloat(LayoutBox box) => box.Element != null && box.Style.Float.Keyword != CssKeywords.None;

        public static int ClearOf(LayoutBox box) => box.Element != null ? box.Style.Clear.Keyword : CssKeywords.None;
    }
}
