using System;

namespace BlazorNative.Mirror
{
    /// <summary>
    /// The DOM's names the encoding uses for the engine's events, keys and modifiers, so that bytes name no engine type
    /// (Mirror-Plan.md N5), and the attributes by which a guest's element says what it listens to.
    /// </summary>
    internal static class MirrorNames
    {
        /// <summary>By <see cref="UiEventType"/>: its DOM event type.</summary>
        private static readonly byte[][] Events =
        [
            "pointermove"u8.ToArray(), "pointerdown"u8.ToArray(), "pointerup"u8.ToArray(), "click"u8.ToArray(), "keydown"u8.ToArray(),
            "keyup"u8.ToArray(), "focus"u8.ToArray(), "blur"u8.ToArray(), "change"u8.ToArray(), "input"u8.ToArray(), "wheel"u8.ToArray(),
            "pointerover"u8.ToArray(), "pointerout"u8.ToArray(), "pointerenter"u8.ToArray(), "pointerleave"u8.ToArray(), "focusin"u8.ToArray(),
            "focusout"u8.ToArray(), "gotpointercapture"u8.ToArray(), "lostpointercapture"u8.ToArray(),
        ];

        /// <summary>By <see cref="UiKey"/>: its DOM key name; empty for <see cref="UiKey.Other"/>, whose character the event carries.</summary>
        private static readonly byte[][] Keys =
        [
            [], "Tab"u8.ToArray(), "Enter"u8.ToArray(), "Escape"u8.ToArray(), " "u8.ToArray(), "Backspace"u8.ToArray(), "Delete"u8.ToArray(),
            "ArrowLeft"u8.ToArray(), "ArrowRight"u8.ToArray(), "ArrowUp"u8.ToArray(), "ArrowDown"u8.ToArray(), "Home"u8.ToArray(),
            "End"u8.ToArray(), "PageUp"u8.ToArray(), "PageDown"u8.ToArray(),
        ];

        public static ReadOnlySpan<byte> Event(UiEventType type) => Events[(int)type];

        /// <summary>The event type named; false for one the engine does not raise.</summary>
        public static bool Event(ReadOnlySpan<byte> name, out UiEventType type)
        {
            for (int i = 0; i < Events.Length; i++)
            {
                if (name.SequenceEqual(Events[i]))
                {
                    type = (UiEventType)i;
                    return true;
                }
            }
            type = default;
            return false;
        }

        public static ReadOnlySpan<byte> Key(UiKey key) => Keys[(int)key];

        public static UiKey Key(ReadOnlySpan<byte> name)
        {
            for (int i = 1; i < Keys.Length; i++)
            {
                if (name.SequenceEqual(Keys[i]))
                    return (UiKey)i;
            }
            return UiKey.Other;
        }

        // The encoding's modifier bits, the DOM's order.
        public static uint Modifiers(UiModifiers modifiers)
            => ((modifiers & UiModifiers.Shift) != 0 ? 1u : 0) | ((modifiers & UiModifiers.Control) != 0 ? 2u : 0)
               | ((modifiers & UiModifiers.Alt) != 0 ? 4u : 0) | ((modifiers & UiModifiers.Meta) != 0 ? 8u : 0);

        public static UiModifiers Modifiers(uint bits)
            => ((bits & 1) != 0 ? UiModifiers.Shift : 0) | ((bits & 2) != 0 ? UiModifiers.Control : 0)
               | ((bits & 4) != 0 ? UiModifiers.Alt : 0) | ((bits & 8) != 0 ? UiModifiers.Meta : 0);

        /// <summary>
        /// What a guest element's attribute says of its events, as Razor's attribute frames name them: <c>on{event}</c> (a
        /// handler), <c>__internal_preventDefault_on{event}</c> and <c>__internal_stopPropagation_on{event}</c>. A renderer
        /// that mirrors writes them as attributes (<c>DomRenderer.MirrorsEvents</c>); the applier keeps them as the element's
        /// event masks and never sets them on the nested element. The <c>mouse</c> names are the pointer events, as the
        /// engine raises one event for both.
        /// </summary>
        public static EventAttribute Attribute(string name, out UiEventType type)
        {
            const string Prevent = "__internal_preventDefault_", Stop = "__internal_stopPropagation_";
            EventAttribute kind = EventAttribute.Listen;
            ReadOnlySpan<char> rest = name;
            if (rest.StartsWith(Prevent, StringComparison.Ordinal))
            {
                kind = EventAttribute.PreventDefault;
                rest = rest[Prevent.Length..];
            }
            else if (rest.StartsWith(Stop, StringComparison.Ordinal))
            {
                kind = EventAttribute.StopPropagation;
                rest = rest[Stop.Length..];
            }
            type = default;
            if (!rest.StartsWith("on", StringComparison.Ordinal))
                return EventAttribute.None;
            UiEventType? found = rest[2..] switch
            {
                "click" => UiEventType.Click,
                "mousedown" or "pointerdown" => UiEventType.PointerDown,
                "mouseup" or "pointerup" => UiEventType.PointerUp,
                "mousemove" or "pointermove" => UiEventType.PointerMove,
                "mouseover" or "pointerover" => UiEventType.PointerOver,
                "mouseout" or "pointerout" => UiEventType.PointerOut,
                "mouseenter" or "pointerenter" => UiEventType.PointerEnter,
                "mouseleave" or "pointerleave" => UiEventType.PointerLeave,
                "keydown" => UiEventType.KeyDown,
                "keyup" => UiEventType.KeyUp,
                "focus" => UiEventType.Focus,
                "blur" => UiEventType.Blur,
                "focusin" => UiEventType.FocusIn,
                "focusout" => UiEventType.FocusOut,
                "gotpointercapture" => UiEventType.GotPointerCapture,
                "lostpointercapture" => UiEventType.LostPointerCapture,
                "input" => UiEventType.Input,
                "change" => UiEventType.Change,
                "wheel" => UiEventType.Wheel,
                _ => null,
            };
            if (found == null)
                return EventAttribute.None;
            type = found.Value;
            return kind;
        }
    }

    /// <summary>What an attribute of a guest element says of its events (<see cref="MirrorNames.Attribute"/>).</summary>
    internal enum EventAttribute : byte
    {
        None,
        Listen,
        PreventDefault,
        StopPropagation,
    }
}
