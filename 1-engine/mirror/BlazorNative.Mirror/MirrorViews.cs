using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BlazorNative.Dom;

namespace BlazorNative.Mirror
{
    /// <summary>
    /// The views a host's page shows in its frames, by the <c>src</c> that names each (Mirror-Plan.md §4: a view is a URL):
    /// the host view's <see cref="FrameResolver"/>, and the appliers driven at the host's frames.
    /// </summary>
    /// <remarks>
    /// The host's loop calls <see cref="Apply"/> before each update and <see cref="Shown"/> after it, and <see cref="Take"/>
    /// on a pass that does not update. A source the views do not hold goes to the resolver that was there before (a file
    /// beside the page, say). A frame whose view stopped (closed, ended, refused) and was removed shows nothing until its
    /// <c>src</c> changes or a view is added under its source again: it does not open its view again by itself, which would
    /// restart a guest that ends at once at the frame rate. On the host's UI thread only.
    /// </remarks>
    public sealed class MirrorViews
    {
        private readonly Interaction _host;
        private readonly FrameResolver _otherwise;
        private readonly Dictionary<string, MirrorApplier> _views = new Dictionary<string, MirrorApplier>(StringComparer.Ordinal);
        private readonly List<MirrorApplier> _appliers = new List<MirrorApplier>();
        private readonly ConditionalWeakTable<Element, string> _stopped = new ConditionalWeakTable<Element, string>();    // a frame whose view stopped: its src then

        /// <summary>Resolves <paramref name="host"/>'s frames through these views from now on.</summary>
        public MirrorViews(Interaction host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _otherwise = host.View.Frames.Resolver;
            host.View.Frames.Resolver = Resolve;
        }

        /// <summary>Shows <paramref name="applier"/>'s view in the frames whose <c>src</c> is <paramref name="source"/>, from their next update.</summary>
        public void Add(string source, MirrorApplier applier)
        {
            ArgumentNullException.ThrowIfNull(applier);
            if (_views.TryGetValue(source, out MirrorApplier old))
                Remove(source, old);
            _views[source] = applier;
            _appliers.Add(applier);
            // Stopped frames under its source resolve anew at the next update, to this view. They stay stopped until it shows
            // in them: a view refused before that leaves them showing nothing, not opening another.
            foreach ((Element frame, string src) in _stopped)
            {
                if (Find(src) == applier)
                    _host.View.Frames.Close(frame);
            }
        }

        /// <summary>Stops showing the view named <paramref name="source"/>; the applier is not closed. Whether there was one.</summary>
        public bool Remove(string source) => _views.TryGetValue(source, out MirrorApplier applier) && Remove(source, applier);

        private bool Remove(string source, MirrorApplier applier)
        {
            _views.Remove(source);
            _appliers.Remove(applier);
            if (applier.Frame != null)
            {
                if (applier.State != MirrorState.Open)
                    _stopped.AddOrUpdate(applier.Frame, applier.Frame.GetAttribute(KnownAtoms.Src));
                _host.View.Frames.Close(applier.Frame);
            }
            return true;
        }

        /// <summary>The applier of the view named <paramref name="source"/>, if any.</summary>
        public MirrorApplier this[string source] => _views.TryGetValue(source, out MirrorApplier applier) ? applier : null;

        /// <summary>Some view has something to apply or to tell its guest: the host should draw a frame.</summary>
        public bool WantsFrame
        {
            get
            {
                foreach (MirrorApplier applier in _appliers)
                {
                    if (applier.WantsFrame)
                        return true;
                }
                return false;
            }
        }

        /// <summary>Before the host's update: each open view applies what its guest sent (<see cref="MirrorApplier.Apply"/>). Whether any changed.</summary>
        public bool Apply()
        {
            bool changed = false;
            for (int i = _appliers.Count - 1; i >= 0; i--)          // backwards: an applier whose guest ended may be removed meanwhile
            {
                if (i < _appliers.Count)
                    changed |= _appliers[i].Apply();
            }
            return changed;
        }

        /// <summary>After the host's update: each view's calls and frame message (<see cref="MirrorApplier.Shown"/>).</summary>
        public void Shown()
        {
            for (int i = _appliers.Count - 1; i >= 0; i--)
            {
                if (i < _appliers.Count)
                    _appliers[i].Shown();
            }
        }

        /// <summary>
        /// Called with a frame's source that no view holds, before the resolver that was there before: a host that starts
        /// its views when a frame first shows them <see cref="Add"/>s one here (Mirror-Plan.md N6), which then shows.
        /// </summary>
        public Action<string> Opening { get; set; }

        /// <summary>
        /// On a pass of the host's loop that does not update (minimised, suspended): each open view takes what its guest sent
        /// without applying it (<see cref="MirrorApplier.Take"/>), so a guest that floods a host that does not draw is refused
        /// at its limit rather than queued without bound.
        /// </summary>
        public void Take()
        {
            for (int i = _appliers.Count - 1; i >= 0; i--)
            {
                if (i < _appliers.Count)
                    _appliers[i].Take();
            }
        }

        /// <summary>
        /// The view a frame's <c>src</c> names: the one added under it, else the one added under the longest source ending in
        /// <c>/</c> it lies under (<c>/apps/{name}/</c> holds <c>/apps/{name}/counter</c>). An absolute URL is matched by its
        /// path, a fragment or query left out. A frame resolved to a view has its guest follow the source
        /// (<see cref="MirrorApplier.Follow"/>), so <c>/apps/{name}/counter</c> shows the guest's counter.
        /// </summary>
        public MirrorApplier Find(string source)
        {
            if (_views.TryGetValue(source, out MirrorApplier exact))
                return exact;
            string path = PathOf(source);
            if (_views.TryGetValue(path, out exact))
                return exact;
            MirrorApplier found = null;
            int longest = 0;
            foreach ((string key, MirrorApplier applier) in _views)
            {
                if (key.Length > longest && key.EndsWith('/') && (path.StartsWith(key, StringComparison.Ordinal) || path.Length == key.Length - 1 && key.StartsWith(path, StringComparison.Ordinal)))
                    (found, longest) = (applier, key.Length);
            }
            return found;
        }

        private static string PathOf(string source)
        {
            int end = source.AsSpan().IndexOfAny('#', '?');
            string url = end >= 0 ? source[..end] : source;
            return Uri.TryCreate(url, UriKind.Absolute, out Uri absolute) && absolute.Scheme != "file" ? absolute.AbsolutePath : url;
        }

        private DocumentView Resolve(Element frame, string source)
        {
            MirrorApplier applier = Find(source);
            if (applier == null && _stopped.TryGetValue(frame, out string stopped))
            {
                if (stopped == frame.GetAttribute(KnownAtoms.Src))
                    return null;
                _stopped.Remove(frame);
            }
            if (applier == null && Opening != null)
            {
                Opening(PathOf(source));
                applier = Find(source);
            }
            if (applier == null)
                return _otherwise?.Invoke(frame, source);
            if (applier.State != MirrorState.Open)
                return null;
            _stopped.Remove(frame);
            applier.Follow(source);
            return applier.Show(_host, frame);
        }
    }
}
