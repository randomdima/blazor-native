using System;
using System.Collections.Generic;
using System.Diagnostics;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Style;

namespace BlazorNative
{
    /// <summary>What <see cref="DocumentView.Update"/> redid.</summary>
    public enum ViewChange : byte
    {
        /// <summary>Nothing was dirty: the display list is as it was.</summary>
        None,

        /// <summary>
        /// Restyled, and only transforms changed: the display list's matrices were rewritten in place, nothing painted
        /// (Performance-Plan.md P18).
        /// </summary>
        Transformed,

        /// <summary>Restyled and painted again, layout kept: only paint-only properties changed.</summary>
        Repainted,

        LaidOut,
    }

    /// <summary>
    /// A document's stages for one viewport (Interaction-Plan.md §3.1, U3.0): style what is dirty, lay out only when a
    /// layout-affecting change or a new size asks for it, and paint when anything changed. A frame with nothing dirty
    /// costs a look at the document's flags.
    /// </summary>
    /// <remarks>
    /// Painting is whole but for what the viewport cannot show, and classifies only the boxes of what changed between
    /// layouts (Performance-Plan.md P15); partitions are not spliced.
    /// </remarks>
    public sealed class DocumentView
    {
        private readonly Document document;
        private readonly StyleEngine style;
        private readonly LayoutEngine layout;
        private readonly Painter _painter;
        private float _width = -1, _height = -1;

        public DocumentView(Document document, StyleEngine style, LayoutEngine layout)
        {
            (this.document, this.style, this.layout) = (document, style, layout);
            document.StateObserver = style.StateChanged;
            style.KeepsTransformChanges = true;
            Scroll = new ScrollState(document, layout);
            Animations = new Animation.Animations(style);
            _painter = new Painter(layout, Scroll) { Selection = Selection };
            layout.DeviceScale = style.DeviceScale;
            Frames = new DocumentFrames(this);
            style.FontMetrics = StyleEngine.FontMetricsOf(layout.Text);
        }

        /// <summary>The nested documents the document's frame elements show (Mirror-Plan.md N1).</summary>
        public DocumentFrames Frames { get; }

        /// <summary>The selection of the document's text outside text controls, which the pointer and Ctrl+A make and Ctrl+C copies.</summary>
        public DocumentSelection Selection { get; } = new DocumentSelection();

        /// <summary>The text fragments painted last with hit regions in <see cref="List"/>: where the pointer finds text positions.</summary>
        internal List<Painter.TextHit> TextHits => _painter.TextHits;

        /// <summary>The interaction made last for this view: the one its frames' interactions hand input and focus back to (Mirror-Plan.md N2).</summary>
        internal Interaction Interaction { get; set; }

        /// <summary>
        /// What a renderer draws: <see cref="List"/> with every shown frame's nested document composed into it
        /// (<see cref="DocumentFrames.List"/>); <see cref="List"/> itself while no frame shows one.
        /// </summary>
        public DisplayList FrameList => Frames.List;

        /// <summary>The view's transitions and animations (Interaction-Plan.md §4.8): while <see cref="Animation.Animations.NeedsFrames"/>, call <see cref="Update"/> every frame.</summary>
        public Animation.Animations Animations { get; }

        /// <summary>Something moves: the viewer should draw again at the display's rate rather than wait for input.</summary>
        public bool NeedsFrames => Animations.NeedsFrames || Frames.NeedsFrames;

        /// <summary>Whether images of the document, or of a shown frame's, are still on their way (<see cref="ImageStore.Pending"/>): the host draws again when they arrive.</summary>
        public bool Loading => layout.Images is { Pending: > 0 } || Frames.Loading;

        /// <summary>How long until a frame can show something new, the shown nested documents' motion included (<see cref="Animation.Animations.NextFrameMilliseconds"/>).</summary>
        public int NextFrameMilliseconds => Math.Min(Animations.NextFrameMilliseconds, Frames.NextFrameMilliseconds);

        /// <summary>The scroll offsets this view paints with (Interaction-Plan.md §4.6).</summary>
        public ScrollState Scroll { get; }

        public Document Document => document;
        public StyleEngine Style => style;

        /// <summary>
        /// The document's sheets, followed: when set (the style engine made with its <see cref="DocumentSheets.List"/>), each
        /// <see cref="Update"/> first reads what changed in the head or behind a loaded sheet (a host's theme sheet,
        /// <see cref="HostedResources"/>), the whole document restyled then. Null: the sheets the engine was made with stay.
        /// </summary>
        public DocumentSheets Sheets { get; init; }

        /// <summary>
        /// Brings the sheets up to date (<see cref="Sheets"/>); whether they changed, the document then marked for restyle.
        /// <see cref="Update"/> calls it first.
        /// </summary>
        public bool RefreshSheets()
        {
            if (Sheets == null || !Sheets.Refresh())
                return false;
            style.SheetsChanged(document);
            return true;
        }

        /// <summary>
        /// What the document's user-preference media features see (<see cref="StyleEngine.SetPreferences"/>, Mirror-Plan.md N3):
        /// a top-level page's from its platform, a nested document's from its host (<see cref="DocumentFrames.SetPreferences"/>).
        /// Setting it restyles only what a flipped <c>@media</c> reaches, at the next <see cref="Update"/>.
        /// </summary>
        public MediaPreferences Preferences
        {
            get => style.Preferences;
            set => style.SetPreferences(value, document);
        }

        /// <summary>
        /// The device pixel ratio the document is styled at (<see cref="StyleEngine.DeviceScale"/>): <see cref="Update"/>'s
        /// size, layout, the display list, hit testing, scroll offsets and the frame are in device px; what the page reads
        /// (<see cref="TryGetBoundingClientRect"/>, events' coordinates) is in CSS px. Setting it restyles and lays out the whole
        /// document; scroll offsets, a field's text's among them, keep their place in CSS px, and nothing transitions
        /// (<see cref="Animation.Animations.Rescaling"/>).
        /// </summary>
        public float DeviceScale
        {
            get => style.DeviceScale;
            set
            {
                float old = style.DeviceScale;
                if (value == old)
                    return;
                style.SetDeviceScale(value, document);
                layout.DeviceScale = value;
                document.DocumentElement?.MarkDirty(NodeFlags.LayoutDirty);   // images and markers size by it with no style changing
                Scroll.Rescale(value / old);
                RescaleFields(document.DocumentElement, value / old);
                Animations.Rescaling = true;
            }
        }

        private static void RescaleFields(Element element, float factor)
        {
            for (; element != null; element = element.NextElementSibling)
            {
                if (element.Control is { ScrollX: > 0 } field)
                    field.ScrollX = (int)MathF.Round(field.ScrollX * factor);
                RescaleFields(element.FirstElementChild, factor);
            }
        }
        public LayoutEngine Layout => layout;
        public DisplayList List { get; } = new DisplayList();

        /// <summary>The canvas stays transparent where the document has no background (<see cref="Painter.TransparentCanvas"/>).</summary>
        public bool TransparentCanvas
        {
            get => _painter.TransparentCanvas;
            set => _painter.TransparentCanvas = value;
        }

        /// <summary>Paint leaves out what the viewport cannot show (<see cref="Painter.Culls"/>); off for comparing with whole lists.</summary>
        public bool Culls
        {
            get => _painter.Culls;
            set => _painter.Culls = value;
        }

        /// <summary>
        /// A restyle or animation frame that changes nothing but transforms (<see cref="StyleChange.Transform"/>) rewrites the
        /// list's matrices in place (<see cref="ViewChange.Transformed"/>) instead of painting (Performance-Plan.md P18). Off,
        /// it paints as any paint-only change does; for A/B measurements and tests.
        /// </summary>
        /// <remarks>
        /// Layout boxes keep their style objects until the next repaint refreshes them, so another painter of <see cref="Layout"/>
        /// calls <see cref="LayoutEngine.RefreshStyles"/> first.
        /// </remarks>
        public bool TransformsInPlace
        {
            get => style.KeepsTransformChanges;
            set => style.KeepsTransformChanges = value;
        }

        /// <summary>The boxes the last paint classified (<see cref="Painter.BoxesClassified"/>); 0 without <see cref="PerformanceDiagnostics"/>.</summary>
        public int BoxesClassified => _painter.BoxesClassified;

        /// <summary>The list's transforms the last <see cref="ViewChange.Transformed"/> update rewrote (<see cref="Painter.TransformsRewritten"/>); 0 without <see cref="PerformanceDiagnostics"/>.</summary>
        public int TransformsRewritten => _painter.TransformsRewritten;

        /// <summary>The last <see cref="Update"/>'s stage times, in milliseconds (0 for a stage that did not run).</summary>
        public double StyleMilliseconds { get; private set; }
        public double LayoutMilliseconds { get; private set; }
        public double PaintMilliseconds { get; private set; }

        /// <summary>The last <see cref="Update"/>'s time for the frames' nested documents (their own stages) and their composition, in milliseconds.</summary>
        public double FramesMilliseconds { get; private set; }

        /// <summary>The last composition's time (<see cref="DocumentFrames"/>), in milliseconds: 0 when the last <see cref="Update"/> composed nothing.</summary>
        public double ComposeMilliseconds { get; internal set; }

        /// <summary>The last <see cref="Update"/>'s stage allocations on this thread, in bytes, over the same spans as the times; 0 without <see cref="PerformanceDiagnostics"/>.</summary>
        public long StyleBytes { get; private set; }
        public long LayoutBytes { get; private set; }
        public long PaintBytes { get; private set; }

        /// <summary>
        /// What the last <see cref="Update"/> redid; <see cref="LayoutEngine.Counters"/> are its layout's only when <see cref="ViewChange.LaidOut"/>.
        /// <see cref="ViewChange.None"/> without <see cref="PerformanceDiagnostics"/>: <see cref="Update"/> returns it.
        /// </summary>
        public ViewChange LastChange { get; private set; }

        /// <summary>The elements the last <see cref="Update"/>'s style stage restyled (<see cref="StyleEngine.ElementsStyled"/> over it); 0 without <see cref="PerformanceDiagnostics"/>.</summary>
        public int ElementsRestyled { get; private set; }

        /// <summary>
        /// Brings <see cref="List"/> up to date with the document at this viewport size, in device px, then the frames'
        /// nested documents and <see cref="FrameList"/> (<see cref="DocumentFrames"/>).
        /// </summary>
        public ViewChange Update(float width, float height)
        {
            ViewChange change = Run(width, height);
            FramesMilliseconds = ComposeMilliseconds = 0;
            if (List.Frames.Count > 0 || Frames.Count > 0 || Frames.Composing)      // composing alone: a frame closed and removed while shown (Tech-Debt S151)
            {
                long start = Stopwatch.GetTimestamp();
                change = Frames.Update(change);
                FramesMilliseconds = Milliseconds(start, Stopwatch.GetTimestamp());
            }
            if (PerformanceDiagnostics.Enabled)
                LastChange = change;
            return change;
        }

        private ViewChange Run(float width, float height)
        {
            StyleMilliseconds = LayoutMilliseconds = PaintMilliseconds = 0;
            int styledBefore = 0;
            if (PerformanceDiagnostics.Enabled)
            {
                StyleBytes = LayoutBytes = PaintBytes = 0;
                ElementsRestyled = 0;
                styledBefore = style.ElementsStyled;
            }
            RefreshSheets();
            if (layout.Images is { Following: true } images)
                images.TakeArrived();                   // a page's images and backgrounds as they arrive (WR12)
            layout.Images?.PresentCanvases();           // what canvases drew since the last frame (WE23)
            bool resized = width != _width || height != _height;
            if (resized)
            {
                style.SetViewport(width, height, document);
                (_width, _height) = (width, height);
            }
            if (Animations.Count > 0)
                Animations.Apply();                     // this frame's values, marking what they change
            List<Element> transformed = style.TransformsChanged;
            if (!resized && (document.Flags & NodeFlags.AnyDirty) == 0 && transformed.Count == 0)
                return ViewChange.None;                 // a new size lays out again even when it restyles nothing
            bool measured = PerformanceDiagnostics.Enabled;
            long start = Stopwatch.GetTimestamp(), allocated = measured ? GC.GetAllocatedBytesForCurrentThread() : 0;
            style.Style(document);
            if ((document.Flags & (NodeFlags.StyleDirty | NodeFlags.ChildStyleDirty)) != 0)
                style.Style(document);                  // descendants of an element whose inherited values animate
            Animations.Rescaling = false;
            long styled = Stopwatch.GetTimestamp(), styledAllocated = measured ? GC.GetAllocatedBytesForCurrentThread() : 0;
            StyleMilliseconds = Milliseconds(start, styled);
            if (measured)
            {
                StyleBytes = styledAllocated - allocated;
                ElementsRestyled = style.ElementsStyled - styledBefore;
            }
            ViewChange change;
            if (resized || (document.Flags & (NodeFlags.LayoutDirty | NodeFlags.ChildLayoutDirty)) != 0)
            {
                layout.Layout(document, width, height);
                Scroll.Clamp();
                change = ViewChange.LaidOut;
            }
            else if ((document.Flags & (NodeFlags.PaintDirty | NodeFlags.ChildPaintDirty)) != 0)
            {
                RefreshStyles();
                change = ViewChange.Repainted;
            }
            else if (transformed.Count > 0)
                change = ViewChange.Transformed;
            else
                return ViewChange.None;                 // restyled to the same values
            long laidOut = Stopwatch.GetTimestamp(), laidOutAllocated = measured ? GC.GetAllocatedBytesForCurrentThread() : 0;
            LayoutMilliseconds = change == ViewChange.LaidOut ? Milliseconds(styled, laidOut) : 0;
            if (measured && change == ViewChange.LaidOut)
                LayoutBytes = laidOutAllocated - styledAllocated;
            bool rewrote = false;
            if (change == ViewChange.Transformed)
            {
                // Boxes keep the style objects they had (touching each costs a cache miss): the next repaint refreshes them.
                int rewritten = _painter.RewriteTransforms(List, transformed);
                rewrote = rewritten >= 0;
                if (rewritten < 0)
                {
                    RefreshStyles();
                    change = ViewChange.Repainted;
                }
                else if (rewritten == 0)
                    change = ViewChange.None;
            }
            if (change is ViewChange.LaidOut or ViewChange.Repainted)
            {
                _boxStylesVersion = StylesVersion;
                _painter.Paint(List);
            }
            if (rewrote)
                transformed.Clear();                    // their flags cleared as they were rewritten
            else if (transformed.Count > 0)
                style.ClearTransformChanges();
            if (change == ViewChange.LaidOut)
                document.ClearFlags(NodeFlags.PaintDirty | NodeFlags.ChildPaintDirty);
            else if (change == ViewChange.Repainted)
                document.ClearMarked(NodeFlags.PaintDirty, NodeFlags.ChildPaintDirty);
            PaintMilliseconds = Milliseconds(laidOut, Stopwatch.GetTimestamp());
            if (measured)
                PaintBytes = GC.GetAllocatedBytesForCurrentThread() - laidOutAllocated;
            return change;
        }

        /// <summary>
        /// Styles and lays out what changed since the last frame, at the last frame's size, leaving the painting to the next
        /// <see cref="Update"/>: what needs boxes between frames (Tab looking for the next rendered element) sees them.
        /// </summary>
        public void EnsureLayout()
        {
            if (_width < 0 || (document.Flags & (NodeFlags.StyleDirty | NodeFlags.ChildStyleDirty | NodeFlags.LayoutDirty | NodeFlags.ChildLayoutDirty)) == 0)
                return;
            style.Style(document);
            Animations.Rescaling = false;
            if ((document.Flags & (NodeFlags.LayoutDirty | NodeFlags.ChildLayoutDirty)) == 0)
                return;
            layout.Layout(document, _width, _height);
            _boxStylesVersion = StylesVersion;
            Scroll.Clamp();
            document.DocumentElement?.MarkDirty(NodeFlags.PaintDirty);     // the next frame paints what was laid out here
        }

        /// <summary>
        /// <paramref name="element"/>'s border box relative to the viewport, in layout units, as the DOM's
        /// <c>getBoundingClientRect</c>: layout brought up to date first, then moved by the scroll offsets of the scrollers
        /// around it, as painting moves it. An inline element's is the union of its pieces' border boxes on every line
        /// (CSSOM View: of its <c>getClientRects</c>). False, with an empty rectangle, for an element that is removed or not
        /// rendered.
        /// </summary>
        /// <remarks>Transforms are not applied: the rectangle is the untransformed box (<see cref="TryGetBoundingClientRect"/> applies them).</remarks>
        public bool TryGetClientRect(Element element, out LayoutRect rect)
        {
            rect = default;
            EnsureLayout();
            LayoutBox box = Anchor(element, out bool inline);
            if (box == null)
                return false;
            rect = Moved(layout.BoxOf(element), box, inside: inline);
            return true;
        }

        /// <summary>
        /// The box <paramref name="element"/>'s client rect is moved from: its principal box, or for an inline element, which
        /// has none, its nearest ancestor's, whose content holds its pieces (<paramref name="inline"/>). Null when it has no box.
        /// </summary>
        private LayoutBox Anchor(Element element, out bool inline)
        {
            inline = false;
            if (element == null || !element.IsConnected)
                return null;
            if (layout.BoxFor(element) is { } box)
                return box;
            if (!layout.HasBox(element))
                return null;
            inline = true;
            for (Element a = element.Parent as Element; a != null; a = a.Parent as Element)
            {
                if (layout.BoxFor(a) is { } outer)
                    return outer;
            }
            return null;
        }

        /// <summary>
        /// <paramref name="element"/>'s border box through its own transform and every ancestor's, as the DOM's
        /// <c>getBoundingClientRect</c>: the bounds of the transformed box, in CSS pixels relative to the viewport. False, with
        /// an empty rectangle, as <see cref="TryGetClientRect"/>.
        /// </summary>
        /// <remarks>
        /// From the current styles and layout at their fractional positions, as Chromium measures, not from the display
        /// list's matrices, which are built about snapped borders and only for what was painted. Layout is in device px: the
        /// bounds are divided by <see cref="DeviceScale"/> here, the page boundary for rectangles (HiDPI-Plan.md §4).
        /// </remarks>
        public bool TryGetBoundingClientRect(Element element, out (float X, float Y, float Width, float Height) bounds)
        {
            bounds = default;
            if (!TryGetClientRect(element, out LayoutRect rect))
                return false;
            Affine matrix = Affine.Identity;
            for (LayoutBox b = Anchor(element, out _); b != null; b = b.Parent)       // an inline's own transform does not apply (TransformOf)
            {
                if (TransformOf(b) is { } own)
                    matrix = own.Then(matrix);
            }
            const float unit = LayoutUnits.PerPixel;
            float left = rect.X / unit, top = rect.Y / unit, right = (rect.X + rect.Width) / unit, bottom = (rect.Y + rect.Height) / unit;
            if (!matrix.IsIdentity)
            {
                (float x0, float y0) = matrix.Apply(left, top);
                (float x1, float y1) = matrix.Apply(right, top);
                (float x2, float y2) = matrix.Apply(right, bottom);
                (float x3, float y3) = matrix.Apply(left, bottom);
                (left, top) = (MathF.Min(MathF.Min(x0, x1), MathF.Min(x2, x3)), MathF.Min(MathF.Min(y0, y1), MathF.Min(y2, y3)));
                (right, bottom) = (MathF.Max(MathF.Max(x0, x1), MathF.Max(x2, x3)), MathF.Max(MathF.Max(y0, y1), MathF.Max(y2, y3)));
            }
            float scale = DeviceScale;
            bounds = scale == 1 ? (left, top, right - left, bottom - top) : (left / scale, top / scale, (right - left) / scale, (bottom - top) / scale);
            return true;
        }

        /// <summary>
        /// <paramref name="box"/>'s own transform about its client rect, where it has one as paint draws it (CSS Transforms 1
        /// §3: not on an inline box); null otherwise.
        /// </summary>
        private Affine? TransformOf(LayoutBox box)
        {
            if (box.Element == null || box.Generated != PseudoElement.None || box.Kind == BoxKind.Inline
                || box.Element.Style is not { } style || style.Transform.Kind != CssValueKind.Transform)
                return null;
            LayoutRect rect = ClientRect(box);
            const float unit = LayoutUnits.PerPixel;
            return Painter.TransformOf(style, rect.X / unit, rect.Y / unit, rect.Width / unit, rect.Height / unit);
        }

        /// <summary>The border box of <paramref name="box"/>, an element's principal box, moved as <see cref="TryGetClientRect"/> says.</summary>
        private LayoutRect ClientRect(LayoutBox box) => Moved(layout.BoxOf(box.Element), box, inside: false);

        /// <summary>
        /// <paramref name="rect"/>, in the page, moved by the scroll and sticky offsets of <paramref name="box"/> and its
        /// ancestors: by <paramref name="box"/>'s own scroll offset only when the rectangle is <paramref name="inside"/> its content.
        /// </summary>
        private LayoutRect Moved(LayoutRect rect, LayoutBox box, bool inside)
        {
            for (LayoutBox b = box; b != null; b = b.Parent)
            {
                if ((b != box || inside) && b.Element != null && (b == layout.Root || b.Style.OverflowX.Keyword != CssKeywords.Visible))
                {
                    (int x, int y) = Scroll.Offset(b.Element);
                    rect = rect with { X = rect.X - x * LayoutUnits.PerPixel, Y = rect.Y - y * LayoutUnits.PerPixel };
                }
                // A fixed box stays where layout put it in the viewport: nothing that scrolls around it moves it.
                if (b.Element != null && b.Style.Position.Keyword == CssKeywords.Fixed)
                    break;
                if (b.Element != null && b.Generated == PseudoElement.None && b.Style.Position.Keyword == CssKeywords.Sticky)
                {
                    (int sx, int sy) = layout.StickyOffset(b, Scroll);    // its geometry has the offset unscrolled; scrolling moves it on
                    rect = rect with { X = rect.X + sx - b.StickyX, Y = rect.Y + sy - b.StickyY };
                }
            }
            return rect;
        }

        /// <summary>
        /// Moves whenever an element's style object may have been replaced: by a restyle, or by the animator outside one. Boxes
        /// hold their element's style object, so they are refreshed when it moved since they were laid out or refreshed.
        /// </summary>
        private int StylesVersion => style.ElementsStyled + Animations.StylesReplaced;

        private int _boxStylesVersion = -1;

        private void RefreshStyles()
        {
            if (StylesVersion != _boxStylesVersion)
                layout.RefreshStyles();                 // not for a scroll or the caret: no style was replaced
        }

        private static double Milliseconds(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;
    }
}
