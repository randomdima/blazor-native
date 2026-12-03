using System;
using System.Collections.Generic;
using BlazorNative.Dom;

namespace BlazorNative.Mirror
{
    /// <summary>
    /// The views a host's page shows in its frames, by the <c>src</c> that names each (Mirror-Plan.md §4: a view is a URL):
    /// the host view's <see cref="FrameResolver"/>, and the appliers driven at the host's frames.
    /// </summary>
    /// <remarks>
    /// The host's loop calls <see cref="Apply"/> before each update and <see cref="Shown"/> after it. A source the views do
    /// not hold goes to the resolver that was there before (a file beside the page, say). On the host's UI thread only.
    /// </remarks>
    public sealed class MirrorViews
    {
        private readonly Interaction _host;
        private readonly FrameResolver _otherwise;
        private readonly Dictionary<string, MirrorApplier> _views = new Dictionary<string, MirrorApplier>(StringComparer.Ordinal);
        private readonly List<MirrorApplier> _appliers = new List<MirrorApplier>();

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
        }

        /// <summary>Stops showing the view named <paramref name="source"/>; the applier is not closed. Whether there was one.</summary>
        public bool Remove(string source) => _views.TryGetValue(source, out MirrorApplier applier) && Remove(source, applier);

        private bool Remove(string source, MirrorApplier applier)
        {
            _views.Remove(source);
            _appliers.Remove(applier);
            if (applier.Frame != null)
                _host.View.Frames.Close(applier.Frame);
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
            foreach (MirrorApplier applier in _appliers)
                changed |= applier.Apply();
            return changed;
        }

        /// <summary>After the host's update: each view's calls and frame message (<see cref="MirrorApplier.Shown"/>).</summary>
        public void Shown()
        {
            foreach (MirrorApplier applier in _appliers)
                applier.Shown();
        }

        private DocumentView Resolve(Element frame, string source)
        {
            if (!_views.TryGetValue(source, out MirrorApplier applier))
                return _otherwise?.Invoke(frame, source);
            return applier.State == MirrorState.Open ? applier.Show(_host, frame) : null;
        }
    }
}
