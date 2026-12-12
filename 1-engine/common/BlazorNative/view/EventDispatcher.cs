using System.Collections.Generic;
using BlazorNative.Dom;

namespace BlazorNative
{
    /// <summary>
    /// Dispatches events to a document's listeners with no view or <see cref="Interaction"/> (Mirror-Plan.md N5): a mirrored
    /// guest, whose document is never laid out, runs the events its host's interaction raised through its own elements.
    /// The path is <see cref="Interaction"/>'s (capturing from the root, at the target, bubbling, until a listener stops
    /// it); no default action follows, as the host has taken them.
    /// </summary>
    /// <remarks>One per thread of dispatch; a listener may dispatch again before its own dispatch ends.</remarks>
    public sealed class EventDispatcher
    {
        private readonly List<UiEventArgs> _events = new List<UiEventArgs>();
        private readonly List<List<Element>> _paths = new List<List<Element>>();
        private int _depth;

        /// <summary>
        /// Dispatches <paramref name="type"/> at <paramref name="target"/>, the point already in CSS px; whether no listener
        /// prevented its default.
        /// </summary>
        public bool Dispatch(UiEventType type, Element target, double x = 0, double y = 0, int button = -1, UiKey key = UiKey.Other,
            UiModifiers modifiers = UiModifiers.None, int text = 0, int deltaX = 0, int deltaY = 0, bool touch = false)
        {
            IDocumentEventHost host = target?.Document.EventHost;
            if (target == null || target.Document.ListenerCount == 0 && host == null)
                return true;
            if (_depth == _events.Count)
            {
                _events.Add(new UiEventArgs());
                _paths.Add(new List<Element>());
            }
            UiEventArgs e = _events[_depth];
            List<Element> path = _paths[_depth];
            _depth++;
            try
            {
                e.Reset(type, target);
                (e.X, e.Y, e.Button, e.Key, e.Modifiers, e.Text, e.DeltaX, e.DeltaY, e.Touch) = (x, y, button, key, modifiers, text, deltaX, deltaY, touch);
                host?.Dispatch(e);
                if (target.Document.ListenerCount == 0 || e.PropagationStopped)
                    return !e.DefaultPrevented;
                path.Clear();
                for (Element element = target; element != null; element = element.Parent as Element)
                    path.Add(element);
                e.Phase = EventPhase.Capturing;
                for (int i = path.Count - 1; i >= 1 && !e.PropagationStopped; i--)
                    Invoke(e, path[i], capture: true);
                e.Phase = EventPhase.AtTarget;
                if (!e.PropagationStopped)
                    Invoke(e, target, capture: null);
                e.Phase = EventPhase.Bubbling;
                for (int i = 1; i < path.Count && e.Bubbles && !e.PropagationStopped; i++)
                    Invoke(e, path[i], capture: false);
                e.Phase = EventPhase.None;
                e.CurrentTarget = null;
                return !e.DefaultPrevented;
            }
            finally
            {
                _depth--;
            }
        }

        private static void Invoke(UiEventArgs e, Element element, bool? capture)
        {
            EventListener[] listeners = element.Listeners;
            if (listeners.Length == 0)
                return;
            e.CurrentTarget = element;
            for (int pass = capture == null ? 0 : 1; pass < 2; pass++)
            {
                bool capturing = capture ?? pass == 0;
                foreach (EventListener listener in listeners)
                {
                    if (listener.Type == e.Type && listener.Capture == capturing)
                        listener.Handler(e);
                }
                if (capture != null)
                    break;
            }
        }
    }
}
