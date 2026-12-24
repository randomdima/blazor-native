using System;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Layout;
using BlazorNative.Style;

namespace BlazorNative.Paint
{
    public sealed partial class Painter
    {
        /// <summary>
        /// Tells <paramref name="images"/> the images of the boxes within <paramref name="ahead"/> device px of what the
        /// viewport and the overflow clips around them show (<see cref="ImageStore.FollowViewport"/>), drawn or not. After a
        /// paint, until the next layout. Inside a transform every box counts, as it does for <see cref="Culls"/>.
        /// </summary>
        internal void FindNearImages(ImageStore images, int ahead)
        {
            LayoutBox root = layout.Root;
            if (root == null || layout.Pass != _classifiedPass)
                return;
            int reach = Math.Min(ahead, LayoutUnits.MaxLength / LayoutUnits.PerPixel / 4) * LayoutUnits.PerPixel;
            Cull near = Culls ? new Cull(-reach, -reach, layout.ViewportWidth + reach, layout.ViewportHeight + reach) : Cull.Everything;
            (int viewportX, int viewportY) = scroll?.Offset(root.Element) ?? default;
            FindNear(images, root, root.X + root.RelativeX - viewportX * LayoutUnits.PerPixel, root.Y + root.RelativeY - viewportY * LayoutUnits.PerPixel, near, reach);
        }

        private void FindNear(ImageStore images, LayoutBox box, int x, int y, Cull near, int reach)
        {
            NoteNear(images, box);
            if (box.Replaced)
                return;
            if ((box.PaintFlags & Transformed) != 0)
                near = Cull.Everything;
            if (Clips(box) && box != layout.Root)
                near = new Cull(Math.Max(near.Left, x - reach), Math.Max(near.Top, y - reach), Math.Min(near.Right, x + box.Width + reach), Math.Min(near.Bottom, y + box.Height + reach));
            (int contentX, int contentY) = Content(box, x, y);
            FindNearInside(images, box, contentX, contentY, near, reach);
        }

        /// <summary>The boxes inside <paramref name="box"/>, or inside an inline box of its, whose container's content goes at (<paramref name="x"/>, <paramref name="y"/>).</summary>
        private void FindNearInside(ImageStore images, LayoutBox box, int x, int y, Cull near, int reach)
        {
            foreach (LayoutBox child in box.Children)
            {
                if (child.Kind == BoxKind.Text)
                    continue;
                if (child.Kind == BoxKind.Inline)
                {
                    NoteNear(images, child);
                    FindNearInside(images, child, x, y, near, reach);
                    continue;
                }
                (int stickyX, int stickyY) = IsLayer(child) ? Sticky(child) : default;
                (int cx, int cy) = scroll != null && IsPositioned(child) && child.Style.Position.Keyword == Css.CssKeywords.Fixed ? PlacedInViewport(child)
                    : (x + child.X + child.RelativeX + stickyX, y + child.Y + child.RelativeY + stickyY);
                if (near.Shows(cx + child.InkLeft, cy + child.InkTop, cx + child.InkRight, cy + child.InkBottom))
                    FindNear(images, child, cx, cy, near, reach);
            }
        }

        private static void NoteNear(ImageStore images, LayoutBox box)
        {
            if (box.Replaced)
                images.Near(box);
            if ((box.PaintFlags & Decorated) == 0)
                return;
            ComputedStyle style = box.Style;
            images.Near(style.BackgroundImage);
            images.Near(style.MaskImage);
        }
    }
}
