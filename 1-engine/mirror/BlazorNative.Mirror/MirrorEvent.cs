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
        public float BoxX, BoxY, BoxWidth, BoxHeight;               // the target's border box where the sender laid it out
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
            if (reader.Version >= 5)
                (e.BoxX, e.BoxY, e.BoxWidth, e.BoxHeight) = (reader.Float(), reader.Float(), reader.Float(), reader.Float());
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

        /// <summary>
        /// The point moved from the sender's layout into <paramref name="box"/>, the target's border box in the receiver's:
        /// at the same place within the target, scaled by the two boxes' sizes, so a listener that measures the target or
        /// what holds it finds the point where the sender's pointer was (Web-Mirror-Plan.md WM4). As it came when the sender
        /// gave no box; an axis the sender's box is empty in keeps its offset from the box's edge.
        /// </summary>
        public void MapInto((float X, float Y, float Width, float Height) box)
        {
            if (BoxWidth == 0 && BoxHeight == 0 && BoxX == 0 && BoxY == 0)
                return;
            X = Map(X, BoxX, BoxWidth, box.X, box.Width);
            Y = Map(Y, BoxY, BoxHeight, box.Y, box.Height);

            static float Map(float at, float from, float fromSize, float to, float toSize)
                => to + (fromSize > 0 ? (at - from) * toSize / fromSize : at - from);
        }

        public readonly void Dispatch(EventDispatcher dispatcher, Element element)
            => dispatcher.Dispatch(Type, element, X, Y, Button, Key, Modifiers, Text, DeltaX, DeltaY, Touch);
    }
}
