using System;
using System.Collections.Generic;
using BlazorNative.Css;
using BlazorNative.Style;

namespace BlazorNative.Layout
{
    /// <summary>
    /// Absolute and fixed positioning (CSS 2.1 §10.3.7, §10.6.4; UI-Engine-Plan.md §4.7): boxes taken out of flow,
    /// laid out once flow is done, in their containing block (the nearest positioned ancestor's padding box, or the
    /// viewport for fixed); insets place them, and without insets they keep their static position.
    /// </summary>
    internal sealed class PositionedLayout(LayoutEngine engine)
    {
        private readonly Queue<LayoutBox> _deferred = new Queue<LayoutBox>();

        public void Begin() => _deferred.Clear();

        public static bool IsOutOfFlow(LayoutBox box)
            => box.Element != null && box.Style.Position.Keyword is CssKeywords.Absolute or CssKeywords.Fixed;

        /// <summary>Queues the box once a pass, whichever of its parent's layouts reaches it: it is laid out after flow, from its static position as the last of them left it.</summary>
        public void Defer(LayoutBox box)
        {
            if (engine.UseMemoisation)
            {
                if (box.Memo.DeferredPass == engine.Pass)
                    return;
                box.Memo.DeferredPass = engine.Pass;
            }
            engine.Counters.Deferred(box);
            _deferred.Enqueue(box);
        }

        /// <summary>Lays out every deferred box, in tree order; boxes deferred while doing so (positioned inside positioned) follow.</summary>
        public void LayoutDeferred()
        {
            while (_deferred.Count > 0)
                Layout(_deferred.Dequeue());
        }

        private void Layout(LayoutBox box)
        {
            bool fixedToViewport = box.Style.Position.Keyword == CssKeywords.Fixed;
            (int cbX, int cbY, int cbWidth, int cbHeight) = fixedToViewport ? (0, 0, engine.ViewportWidth, engine.ViewportHeight) : ContainingBlock(box);
            var style = box.Style;
            int? left = BlockLayout.Resolve(style.Left, cbWidth), right = BlockLayout.Resolve(style.Right, cbWidth);
            int? top = BlockLayout.Resolve(style.Top, cbHeight), bottom = BlockLayout.Resolve(style.Bottom, cbHeight);
            (int parentX, int parentY) = PageOrigin(box.Parent);
            // Percentages refer to the containing block; the insets, or the static position without either, only narrow
            // what an auto size fills or shrinks within (CSS 2.1 §10.3.7: an auto left is the static position, or 0 beside a right).
            BlockLayout.BoxModel(box, cbWidth);
            bool bothX = left != null && right != null, bothY = top != null && bottom != null;
            bool stretch = bothX && style.Width.IsKeyword(CssKeywords.Auto);
            int available = cbWidth - (left ?? (right == null ? parentX + box.StaticX - cbX : 0)) - (right ?? 0);
            int content = engine.Block.UsedWidth(box, cbWidth, stretch ? available : Math.Max(0, available), cbHeight, shrinkToFit: !stretch, autoMargins: bothX);
            engine.Block.LayoutAtContentWidth(box, content, cbWidth, cbHeight, bothY ? StretchedHeight(box, cbHeight - top.Value - bottom.Value, cbHeight) : -1);
            if (bothY)
                AutoMarginsBetween(box, cbHeight - top.Value - bottom.Value);

            int x = left != null ? cbX + left.Value + box.MarginLeft
                : right != null ? cbX + cbWidth - right.Value - box.MarginRight - box.Width
                : parentX + box.StaticX + box.MarginLeft;
            int y = top != null ? cbY + top.Value + box.MarginTop
                : bottom != null ? cbY + cbHeight - bottom.Value - box.MarginBottom - box.Height
                : parentY + box.StaticY + box.MarginTop;
            box.X = x - parentX;
            box.Y = y - parentY;
            box.RelativeX = box.RelativeY = 0;
        }

        /// <summary>
        /// The border-box height of a box between top and bottom insets <paramref name="between"/> apart: with an auto height
        /// it fills the space less its margins, clamped (CSS 2.1 §10.6.4); -1 when its own height or aspect-ratio sizes it.
        /// </summary>
        private static int StretchedHeight(LayoutBox box, int between, int cbHeight)
        {
            ComputedStyle style = box.Style;
            if (box.Replaced || !style.Height.IsKeyword(CssKeywords.Auto) || BlockLayout.RatioOf(style) != null)
                return -1;
            int vertical = box.BorderTop + box.PaddingTop + box.PaddingBottom + box.BorderBottom;
            return BlockLayout.ClampHeight(box, between - box.MarginTop - box.MarginBottom - vertical, cbHeight, vertical) + vertical;
        }

        /// <summary>Auto top and bottom margins take what the box leaves between its insets, shared equally when both are auto; else they stay 0.</summary>
        private static void AutoMarginsBetween(LayoutBox box, int between)
        {
            bool autoTop = box.Style.MarginTop.IsKeyword(CssKeywords.Auto), autoBottom = box.Style.MarginBottom.IsKeyword(CssKeywords.Auto);
            int rest = between - box.Height - (autoTop ? 0 : box.MarginTop) - (autoBottom ? 0 : box.MarginBottom);
            if (autoTop && autoBottom)
            {
                box.MarginTop = rest / 2;
                box.MarginBottom = rest - box.MarginTop;
            }
            else if (autoTop)
                box.MarginTop = rest;
            else if (autoBottom)
                box.MarginBottom = rest;
        }

        /// <summary>The padding box of the nearest positioned ancestor, else the initial containing block, in page coordinates.</summary>
        private (int X, int Y, int Width, int Height) ContainingBlock(LayoutBox box)
        {
            for (LayoutBox ancestor = box.Parent; ancestor != null; ancestor = ancestor.Parent)
            {
                if (ancestor.Element == null || ancestor.Style.Position.Keyword == CssKeywords.Static)
                    continue;
                (int x, int y) = PageOrigin(ancestor);
                return (x + ancestor.BorderLeft, y + ancestor.BorderTop, ancestor.Width - ancestor.BorderLeft - ancestor.BorderRight,
                        ancestor.Height - ancestor.BorderTop - ancestor.BorderBottom);
            }
            return (0, 0, engine.ViewportWidth, engine.ViewportHeight);
        }

        /// <summary>A box's border-box origin in the page, sticky offsets left out: its own and its ancestors' positions and relative offsets.</summary>
        internal static (int X, int Y) PageOrigin(LayoutBox box)
        {
            int x = 0, y = 0;
            for (; box != null; box = box.Parent)
            {
                if (box.Kind is BoxKind.Inline or BoxKind.Text)
                    continue;
                x += box.X + box.RelativeX;
                y += box.Y + box.RelativeY;
            }
            return (x, y);
        }
    }
}
