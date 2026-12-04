using BlazorNative.Dom;

namespace BlazorNative.Mirror
{
    /// <summary>
    /// One <c>Event</c> record of an events message (<see cref="MirrorEncoding"/>), as a guest or a fan-out takes it: the
    /// target by id, the DOM's event, and the target's control state as the sender's default actions left it.
    /// </summary>
    internal struct MirrorEvent
    {
        public int Sequence, Target;
        public bool Known;                                          // a type the engine raises
        public UiEventType Type;
        public float X, Y;
        public int Button, Text, DeltaX, DeltaY;
        public UiKey Key;
        public UiModifiers Modifiers;
        public bool Touch;
        public byte State;                                          // 0 none, 1 text, 2 checkable or open, 3 select
        public string Value;
        public int Anchor, Focus, Option;
        public bool On;

        /// <summary>The record after its operation's byte.</summary>
        public static MirrorEvent Read(ref MirrorReader reader)
        {
            if (reader.Op() != MirrorOp.Event)
                throw new MirrorFormatException("an events message holds only events");
            var e = new MirrorEvent { Sequence = reader.Id(), Target = reader.Id() };
            e.Known = MirrorNames.Event(reader.Utf8(), out e.Type);
            (e.X, e.Y) = (reader.Float(), reader.Float());
            e.Button = reader.Int();
            e.Key = MirrorNames.Key(reader.Utf8());
            uint text = reader.UInt();
            if (text != 0 && !System.Text.Rune.IsValid(text))
                throw new MirrorFormatException($"an event's character {text:X} is not a Unicode scalar");
            e.Text = (int)text;
            e.Modifiers = MirrorNames.Modifiers(reader.UInt());
            (e.DeltaX, e.DeltaY) = (reader.Int(), reader.Int());
            e.Touch = reader.Byte() != 0;
            e.State = reader.Byte();
            switch (e.State)
            {
                case 1:
                    (e.Value, e.Anchor, e.Focus) = (reader.String(), reader.Id(), reader.Id());
                    break;
                case 2:
                    e.On = reader.Byte() != 0;
                    break;
                case 3:
                    e.Option = reader.Id();
                    break;
            }
            return e;
        }

        /// <summary>
        /// <paramref name="element"/>'s control takes the state the event carries, before its listeners run;
        /// <paramref name="option"/> is the chosen option's element, null when its id is stale. Whether the event carried state.
        /// </summary>
        public readonly bool TakeState(Element element, Element option)
        {
            if (State == 2 && Openable(element))
            {
                if (element.GetAttribute("open") != null != On)
                {
                    if (On)
                        element.SetAttribute("open", "");
                    else
                        element.RemoveAttribute("open");
                }
                return true;
            }
            if (State == 0 || FormControl.Of(element) is not { } control)
                return false;
            if (State == 1 && control.IsText)
            {
                if (control.Value != Value)
                    control.Value = Value;
                if (control.Anchor != Anchor || control.Focus != Focus)
                    control.SelectRange(Anchor, Focus);
            }
            else if (State == 2)
                control.Checked = On;
            else if (State == 3 && option != null && control.HasOption(option) && control.SelectedOption != option)
                control.Choose(option);
            return true;
        }

        /// <summary>A <c>details</c> or <c>dialog</c>, whose state 2 is its <c>open</c> attribute: a viewer's browser opens and closes them itself (Web-Mirror-Plan.md WM2).</summary>
        private static bool Openable(Element element)
            => element.Document.Atoms.Name(element.Tag) is "details" or "dialog";

        public readonly void Dispatch(EventDispatcher dispatcher, Element element)
            => dispatcher.Dispatch(Type, element, X, Y, Button, Key, Modifiers, Text, DeltaX, DeltaY, Touch);
    }
}
