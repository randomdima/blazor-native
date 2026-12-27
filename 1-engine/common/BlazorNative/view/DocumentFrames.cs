using System;
using System.Collections.Generic;
using System.Diagnostics;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Images;
using BlazorNative.Paint;

namespace BlazorNative
{
    /// <summary>
    /// The host's answer to what a frame element's <c>src</c> names (Mirror-Plan.md §4, N1): the view of the nested document
    /// it shows, or null for none. Called once per frame element and source, when the frame is first shown with it.
    /// </summary>
    /// <remarks>
    /// The view must lay out with the host's text port (its glyph runs name the host's fonts); its images may be in a
    /// store of its own. <see cref="DocumentLoader.Resolver"/> loads a document through a resource port; a host that shows
    /// other apps' views resolves their URLs to the documents it keeps for them (Hosting-Model-Plan.md §4, HM3).
    /// </remarks>
    public delegate DocumentView FrameResolver(Element frame, string source);

    /// <summary>
    /// The nested documents a view's frame elements (<c>iframe</c>) show (Mirror-Plan.md N1), and the frame's display
    /// list that draws them with the host. Each is a document of its own: its sheets, viewport (the frame's content box),
    /// root scrolling and canvas, transparent where it has no background, as Chromium's frames are.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A frame is a layout boundary: each nested document is styled, laid out and painted by its own view, at its frame's
    /// content box, after the host's update, so a change on either side redoes only that side's stages; a new frame size
    /// lays the nested document out again. A frame the host did not paint (<c>display: none</c>, detached, culled, hidden)
    /// is not updated at all, its document's changes kept for its next update.
    /// </para>
    /// <para>
    /// Composition copies the host's list and each shown nested document's list, moved to its frame's content box, into
    /// one list (<see cref="List"/>), when any of them was painted again; when they only rewrote transforms
    /// (Performance-Plan.md P18) only the matrices are rewritten. Its hit regions and partitions are none: hit testing
    /// stays with each document's own list (Mirror-Plan.md N2).
    /// </para>
    /// </remarks>
    public sealed class DocumentFrames
    {
        /// <summary>How deep frames nest: a document that frames itself stops here.</summary>
        public const int MaxDepth = 16;

        private sealed class Frame
        {
            public bool Resolved;
            public string Source;
            public DocumentView View;
            public Interaction Interaction;

            /// <summary>The source's fragment, scrolled to once the document is first laid out, as a browser does on load.</summary>
            public string Fragment;

            /// <summary>Where a link followed in the nested document leads, resolved at the next update; the frame's <c>src</c> is unchanged, as a browser's.</summary>
            public string Navigation;
        }

        /// <summary>A list composed into <see cref="_composed"/>: as it was then, where its transforms start, and how it was placed.</summary>
        private struct Source
        {
            public DisplayList List;
            public int Painted, Rewritten, Transforms, X, Y;

            /// <summary>The composed list's transform in force around the frame (-1 for none), which the list's matrices compose with.</summary>
            public int HostTransform;
        }

        private readonly DocumentView _host;
        private readonly Dictionary<Element, Frame> _frames = new Dictionary<Element, Frame>();

        // Per frame of the host's list: the shown nested view, or null.
        private readonly List<DocumentView> _shown = new List<DocumentView>();
        private readonly DisplayList _composed = new DisplayList();
        private readonly List<Source> _sources = new List<Source>();
        private bool _composing;
        private int _depth;

        // Composing: the host's transforms in force, and the clips in the target's coordinates (Unclipped inside a transform).
        private readonly List<int> _hostTransforms = new List<int>();
        private readonly List<PixelRect> _clips = new List<PixelRect>();
        private static readonly PixelRect Unclipped = new PixelRect(int.MinValue / 2, int.MinValue / 2, int.MaxValue, int.MaxValue);

        internal DocumentFrames(DocumentView host) => _host = host;

        /// <summary>Resolves the frames' sources; none (null) shows nothing in them. Set, every frame's source is resolved anew when it is next shown.</summary>
        public FrameResolver Resolver
        {
            get => _resolver;
            set
            {
                _resolver = value;
                _frames.Clear();
                _viewsChanged = true;
            }
        }

        private FrameResolver _resolver;

        /// <summary>The list that draws the host and its shown frames: <see cref="DocumentView.List"/> itself while no frame shows a document.</summary>
        public DisplayList List => _composing ? _composed : _host.List;

        /// <summary><see cref="List"/> is the composed list: true until an update finds no frame showing a document.</summary>
        public bool Composing => _composing;

        /// <summary>The frame elements whose source was resolved, shown or not.</summary>
        public int Count => _frames.Count;

        /// <summary>The view of <paramref name="frame"/>'s nested document, once the frame has been shown; null before, or when its source resolved to none.</summary>
        public DocumentView ViewOf(Element frame) => frame != null && _frames.TryGetValue(frame, out Frame f) ? f.View : null;

        /// <summary>
        /// What drives <paramref name="frame"/>'s nested document (<see cref="ViewOf"/>): its target, focus, scrolling and the
        /// input the host's <see cref="Interaction"/> routes into it (Mirror-Plan.md N2).
        /// </summary>
        public Interaction InteractionOf(Element frame) => frame != null && _frames.TryGetValue(frame, out Frame f) ? f.Interaction : null;

        /// <summary>Forgets <paramref name="frame"/>'s nested document: shown again, its source is resolved anew. False when it had none.</summary>
        public bool Close(Element frame) => frame != null && _frames.Remove(frame) && (_viewsChanged = true);

        /// <summary>
        /// Has <paramref name="frame"/> show what <paramref name="source"/> names from its next update, through the resolver,
        /// as a link followed in it does: its <c>src</c> stays, and a new <c>src</c> wins. A resolver that answers later than
        /// it is asked (a guest's frames, Mirror-Plan.md N10) shows its answer so. A frame not shown yet resolves its <c>src</c>
        /// when first shown, or this navigation where it has none (a <c>srcdoc</c> frame whose document a host made before
        /// the page's first update). False for no frame.
        /// </summary>
        public bool Navigate(Element frame, string source)
        {
            if (frame == null)
                return false;
            if (!_frames.TryGetValue(frame, out Frame shown))
                _frames.Add(frame, shown = new Frame());
            shown.Navigation = source;
            return true;
        }

        private readonly Dictionary<Element, MediaPreferences> _preferences = new Dictionary<Element, MediaPreferences>();

        /// <summary>
        /// The preferences <paramref name="frame"/>'s nested document's media features see (Mirror-Plan.md N3): a host's
        /// theme for one view; null, the host document's own (<see cref="DocumentView.Preferences"/>), which is the default.
        /// Kept for the element across sources and <see cref="Close"/>; applied when the frame is next shown, restyling only
        /// what a flipped <c>@media</c> reaches. For the host app's services, never its components.
        /// </summary>
        public void SetPreferences(Element frame, MediaPreferences? preferences)
        {
            ArgumentNullException.ThrowIfNull(frame);
            if (preferences is { } set)
                _preferences[frame] = set;
            else
                _preferences.Remove(frame);
        }

        /// <summary>The preferences <paramref name="frame"/>'s nested document sees: its own (<see cref="SetPreferences"/>), else its host's.</summary>
        public MediaPreferences PreferencesOf(Element frame)
            => frame != null && _preferences.TryGetValue(frame, out MediaPreferences own) ? own : _host.Preferences;

        /// <summary>A shown nested document has something moving (<see cref="DocumentView.NeedsFrames"/>).</summary>
        public bool NeedsFrames
        {
            get
            {
                foreach (DocumentView view in _shown)
                {
                    if (view != null && view.NeedsFrames)
                        return true;
                }
                return false;
            }
        }

        /// <summary>A shown nested document's images are still on their way (<see cref="DocumentView.Loading"/>).</summary>
        public bool Loading
        {
            get
            {
                foreach (DocumentView view in _shown)
                {
                    if (view != null && view.Loading)
                        return true;
                }
                return false;
            }
        }

        /// <summary>The soonest any shown nested document can show something new (<see cref="DocumentView.NextFrameMilliseconds"/>).</summary>
        public int NextFrameMilliseconds
        {
            get
            {
                int wait = int.MaxValue;
                foreach (DocumentView view in _shown)
                {
                    if (view != null)
                        wait = Math.Min(wait, view.NextFrameMilliseconds);
                }
                return wait;
            }
        }

        /// <summary>
        /// Brings every frame the host painted up to date at its content box, then <see cref="List"/> with them; what the
        /// frame as a whole redid, given what the host redid.
        /// </summary>
        internal ViewChange Update(ViewChange host)
        {
            ForgetRemoved();
            DisplayList list = _host.List;
            if (list.Frames.Count == 0 && !_composing)
            {
                _shown.Clear();
                ForgetLeftImages();
                return host;
            }
            bool changed = false, composing = false;
            _shown.Clear();
            foreach (DisplayFrame shown in list.Frames)
            {
                Frame frame = FrameOf(shown.Element, ref changed);
                DocumentView view = frame.View;
                if (view != null)
                {
                    view.DeviceScale = _host.DeviceScale;
                    view.Preferences = PreferencesOf(shown.Element);
                    view.EmbedderDark = shown.Element.Style is { } embedder && _host.Style.IsDark(embedder);
                    view.Update(shown.Content.Width, shown.Content.Height);
                    if (frame.Fragment != null)
                    {
                        frame.Interaction.SetTarget(frame.Fragment);
                        frame.Fragment = null;
                        view.Update(shown.Content.Width, shown.Content.Height);
                    }
                    composing = true;
                }
                _shown.Add(view);
            }
            if (composing != _composing)
                (_composing, changed) = (composing, true);
            if (!_composing)
            {
                ForgetLeftImages();                     // the last frame went: nothing composes again
                return changed ? Larger(host, ViewChange.Repainted) : host;
            }
            if (changed || Repainted())
            {
                Compose();
                return Larger(host, ViewChange.Repainted);
            }
            if (Rewritten())
            {
                RewriteTransforms();
                return Larger(host, ViewChange.Transformed);
            }
            ForgetLeftImages();                         // a frame's store released what no list shows (ImageStore.ReleaseUnused)
            return host;
        }

        private readonly List<Element> _removed = new List<Element>();

        // Whether a frame's view changed or went since the host's store last forgot what it adopted (ForgetLeftImages).
        private bool _viewsChanged;
        private readonly HashSet<ImageStore> _framesImages = new HashSet<ImageStore>();

        /// <summary>
        /// Forgets the frames whose element is no longer in the page (Web-Pages-Plan.md WE7): a removed <c>iframe</c>'s view
        /// and its document were kept until <see cref="Close"/>, which a host removing frames did not know to call. One kept
        /// in the page but not painted (hidden) keeps its document.
        /// </summary>
        private void ForgetRemoved()
        {
            if (_frames.Count == 0)
                return;
            foreach (Element element in _frames.Keys)
            {
                if (!element.IsConnected)
                    _removed.Add(element);
            }
            foreach (Element element in _removed)
                _frames.Remove(element);
            _viewsChanged |= _removed.Count > 0;
            _removed.Clear();
        }

        private static ViewChange Larger(ViewChange a, ViewChange b) => a > b ? a : b;

        private Frame FrameOf(Element element, ref bool changed)
        {
            string source = element.GetAttribute(KnownAtoms.Src);
            if (!_frames.TryGetValue(element, out Frame frame))
            {
                frame = new Frame();
                _frames.Add(element, frame);
            }
            bool sourceChanged = !frame.Resolved || !string.Equals(frame.Source, source, StringComparison.Ordinal);
            if (!sourceChanged && frame.Navigation == null)
                return frame;
            changed = true;
            // A new src wins over a link followed before it; a frame first shown with no src takes a navigation given before.
            string shown = sourceChanged && (frame.Resolved || !string.IsNullOrEmpty(source) || frame.Navigation == null) ? source : frame.Navigation;
            (DocumentView before, Interaction interaction) = (frame.View, frame.Interaction);
            (frame.Resolved, frame.Source, frame.Navigation, frame.Interaction, frame.Fragment) = (true, source, null, null, null);
            frame.View = string.IsNullOrEmpty(shown) || _resolver == null || _depth >= MaxDepth ? null : _resolver(element, shown);
            _viewsChanged |= frame.View != before;
            if (frame.View is { } view)
            {
                if (view == before && interaction != null)
                    frame.Interaction = interaction;                    // the same document under another URL (a view's route): its focus and hover kept
                else
                    frame.Interaction = NewInteraction(element, view);
                int hash = shown.IndexOf('#');
                frame.Fragment = hash >= 0 && hash < shown.Length - 1 ? shown[(hash + 1)..] : null;
            }
            return frame;
        }

        // Its own method: a lambda capturing FrameOf's parameter would allocate its closure on every FrameOf.
        private Interaction NewInteraction(Element element, DocumentView view)
        {
            view.TransparentCanvas = true;
            view.Frames._depth = _depth + 1;
            if (view.Layout.Images is { } images && _host.Layout.Images?.Arrived is { } wake)
                images.Arrived ??= wake;                                // its images' arrivals wake the host's loop (WR12)
            var interaction = new Interaction(view, view.Style);
            interaction.Nest(_host, element);
            interaction.NavigationRequested += href => Follow(element, view, href);
            return interaction;
        }

        /// <summary>
        /// A link followed in <paramref name="frame"/>'s document (<see cref="Interaction.NavigationRequested"/>): the frame
        /// navigates, as a browser's frame does for a link without a <c>target</c>, at the host's next update (which follows
        /// the input that followed it), through the resolver, to <paramref name="href"/> resolved relative to that document
        /// (its sheets' location and resource port); the element's <c>src</c> stays.
        /// </summary>
        private void Follow(Element frame, DocumentView from, string href)
        {
            if (!_frames.TryGetValue(frame, out Frame shown) || shown.View != from)
                return;
            int end = href.AsSpan().IndexOfAny('#', '?');
            string url = end >= 0 ? href[..end] : href, rest = end >= 0 ? href[end..] : "";
            shown.Navigation = from.Sheets is { } sheets ? sheets.Resources.Locate(url.Length > 0 ? url : sheets.BaseLocation, sheets.BaseLocation) + rest : href;
        }

        /// <summary>Whether a list composed was painted again since, or the frames shown are others.</summary>
        private bool Repainted()
        {
            if (_sources.Count == 0 || _sources[0].List != _host.List || _sources[0].Painted != _host.List.Painted)
                return true;
            int s = 1;
            foreach (DocumentView view in _shown)
            {
                if (view == null)
                    continue;
                DisplayList list = view.FrameList;
                if (s >= _sources.Count || _sources[s].List != list || _sources[s].Painted != list.Painted)
                    return true;
                s++;
            }
            return s != _sources.Count;
        }

        private bool Rewritten()
        {
            foreach (Source source in _sources)
            {
                if (source.List.TransformsRewritten != source.Rewritten)
                    return true;
            }
            return false;
        }

        private void Compose()
        {
            long start = Stopwatch.GetTimestamp();
            DisplayList host = _host.List, target = _composed;
            ImageStore images = _host.Layout.Images ??= new ImageStore();
            ForgetLeftImages();
            target.Clear();
            (target.Width, target.Height) = (host.Width, host.Height);
            target.Borders.AddRange(host.Borders);
            target.Gradients.AddRange(host.Gradients);
            target.Shadows.AddRange(host.Shadows);
            target.Stops.AddRange(host.Stops);
            target.Tilings.AddRange(host.Tilings);
            target.Runs.AddRange(host.Runs);
            target.Glyphs.AddRange(host.Glyphs);
            target.Fonts.AddRange(host.Fonts);
            target.Transforms.AddRange(host.Transforms);
            _sources.Clear();
            _sources.Add(new Source { List = host, Painted = host.Painted, Rewritten = host.TransformsRewritten, HostTransform = -1 });
            _hostTransforms.Clear();
            _clips.Clear();
            _clips.Add(Unclipped);
            foreach (DisplayCommand command in host.Commands)
            {
                switch (command.Kind)
                {
                    case DisplayCommandKind.PushTransform:
                        _hostTransforms.Add(command.Index);
                        break;
                    case DisplayCommandKind.PopTransform:
                        _hostTransforms.RemoveAt(_hostTransforms.Count - 1);
                        break;
                    case DisplayCommandKind.PushClip:
                        _clips.Add(_hostTransforms.Count == 0 ? Intersect(_clips[^1], command.Rect) : Unclipped);
                        break;
                    case DisplayCommandKind.PopClip:
                        _clips.RemoveAt(_clips.Count - 1);
                        break;
                    case DisplayCommandKind.Frame:
                        if (_shown[command.Index] is { } view)
                            Append(view.FrameList, view.Layout.Images, images, command.Rect.X, command.Rect.Y);
                        continue;
                }
                target.Commands.Add(command);
            }
            _host.ComposeMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        /// <summary>
        /// Has the host's store forget the images it adopted from documents no frame holds any more (left, removed or
        /// closed), and those a frame's store released (its own frames' left, its svgs and canvases gone); a frame hidden
        /// but kept keeps its document's. Nothing is done while no frame's view changed and none released any.
        /// </summary>
        private void ForgetLeftImages()
        {
            if (_host.Layout.Images is not { } images || !(_viewsChanged || images.SourcesReleased))
                return;
            _viewsChanged = false;
            foreach (Frame frame in _frames.Values)
            {
                if (frame.View?.Layout.Images is { } own)
                    _framesImages.Add(own);
            }
            images.ForgetAdoptedExcept(_framesImages);
            _framesImages.Clear();
        }

        /// <summary>
        /// <paramref name="list"/>'s commands and what they refer to, moved by (<paramref name="x"/>, <paramref name="y"/>),
        /// its images adopted into <paramref name="images"/>; its matrices composed with the host's transform in force.
        /// </summary>
        private void Append(DisplayList list, ImageStore own, ImageStore images, int x, int y)
        {
            DisplayList target = _composed;
            int borders = target.Borders.Count, gradients = target.Gradients.Count, shadows = target.Shadows.Count, stops = target.Stops.Count;
            int runs = target.Runs.Count, glyphs = target.Glyphs.Count, transforms = target.Transforms.Count, tilings = target.Tilings.Count;
            var source = new Source
            {
                List = list, Painted = list.Painted, Rewritten = list.TransformsRewritten, Transforms = transforms, X = x, Y = y,
                HostTransform = _hostTransforms.Count > 0 ? _hostTransforms[^1] : -1,
            };
            _sources.Add(source);
            target.Borders.AddRange(list.Borders);
            foreach (GradientFill g in list.Gradients)
                target.Gradients.Add(g with { StartX = g.StartX + x, StartY = g.StartY + y, EndX = g.EndX + x, EndY = g.EndY + y, FirstStop = g.FirstStop + stops });
            target.Stops.AddRange(list.Stops);
            foreach (ShadowFill s in list.Shadows)
                target.Shadows.Add(s with { X = s.X + x, Y = s.Y + y, Cut = Moved(s.Cut, x, y) });
            target.Fonts.AddRange(list.Fonts);
            foreach (GlyphRun run in list.Runs)
                target.Runs.Add(run with { FirstGlyph = run.FirstGlyph + glyphs });
            foreach (ImageTiling t in list.Tilings)
                target.Tilings.Add(t with { Image = images.Adopt(own, t.Image), X = t.X + x, Y = t.Y + y });
            foreach (PlacedGlyph glyph in list.Glyphs)
                target.Glyphs.Add(glyph with { PenX = glyph.PenX + x, PenY = glyph.PenY + y });
            // A transform's clip is the target's: inside a host transform only the host's is known there.
            PixelRect outer = source.HostTransform >= 0 ? target.Transforms[source.HostTransform].Outer : _clips[^1];
            foreach (DisplayTransform t in list.Transforms)
                target.Transforms.Add(new DisplayTransform(Matrix(source, t.Matrix), source.HostTransform >= 0 ? outer : Intersect(Moved(t.Outer, x, y), outer)));
            foreach (DisplayCommand command in list.Commands)
            {
                DisplayCommand moved = command;
                moved.Rect = Moved(command.Rect, x, y);
                switch (command.Kind)
                {
                    case DisplayCommandKind.Gradient:
                        moved.Index += gradients;
                        break;
                    case DisplayCommandKind.Border:
                        moved.Index += borders;
                        break;
                    case DisplayCommandKind.Glyphs:
                        moved.Index += runs;
                        break;
                    case DisplayCommandKind.Shadow:
                        moved.Index += shadows;
                        break;
                    case DisplayCommandKind.Image:
                        moved.Index = images.Adopt(own, command.Index);
                        break;
                    case DisplayCommandKind.Tiles:
                        moved.Index += tilings;
                        break;
                    case DisplayCommandKind.PushTransform:
                        moved.Index += transforms;
                        break;
                    case DisplayCommandKind.Frame:
                        continue;                       // a list composed has none
                }
                target.Commands.Add(moved);
            }
        }

        /// <summary>The matrices alone changed since <see cref="Compose"/>: rewritten in place, as the lists composed rewrote theirs.</summary>
        private void RewriteTransforms()
        {
            List<DisplayTransform> transforms = _composed.Transforms;
            for (int s = 0; s < _sources.Count; s++)
            {
                Source source = _sources[s];
                for (int i = 0; i < source.List.Transforms.Count; i++)
                {
                    int at = source.Transforms + i;
                    transforms[at] = transforms[at] with { Matrix = s == 0 ? source.List.Transforms[i].Matrix : Matrix(source, source.List.Transforms[i].Matrix) };
                }
                source.Rewritten = source.List.TransformsRewritten;
                _sources[s] = source;
            }
            _composed.TransformsWereRewritten();
        }

        /// <summary>
        /// A nested list's matrix in the composed list: moved to its frame, inside the host's transform in force. The commands
        /// it draws were moved to the frame already (<see cref="Append"/>), so the matrix is taken about the frame's origin:
        /// moved back, applied, moved again.
        /// </summary>
        private Affine Matrix(Source source, Affine matrix)
        {
            Affine moved = Affine.Translation(source.X, source.Y).Then(matrix).Then(Affine.Translation(-source.X, -source.Y));
            return source.HostTransform >= 0 ? _composed.Transforms[source.HostTransform].Matrix.Then(moved) : moved;
        }

        private static PixelRect Moved(PixelRect r, int x, int y) => r with { X = r.X + x, Y = r.Y + y };

        private static PixelRect Intersect(PixelRect a, PixelRect b)
        {
            int left = Math.Max(a.X, b.X), top = Math.Max(a.Y, b.Y);
            int right = (int)Math.Min((long)a.X + a.Width, (long)b.X + b.Width), bottom = (int)Math.Min((long)a.Y + a.Height, (long)b.Y + b.Height);
            return new PixelRect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
        }
    }
}
