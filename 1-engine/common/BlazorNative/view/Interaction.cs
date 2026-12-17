using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Paint;
using BlazorNative.Style;

namespace BlazorNative
{
    public enum UiEventType : byte
    {
        PointerMove,
        PointerDown,
        PointerUp,

        /// <summary>A primary button pressed and released: on the nearest common ancestor of where it went down and up (UI Events §3.5).</summary>
        Click,

        /// <summary>A key went down, to the focused element (the body without one, as Chromium); <see cref="UiEvent.Button"/> holds the <see cref="UiKey"/>.</summary>
        KeyDown,
        KeyUp,
        Focus,
        Blur,

        /// <summary>A control's checkedness changed, or a text control's value as it lost the focus.</summary>
        Change,

        /// <summary>A text control's value changed by an edit.</summary>
        Input,

        /// <summary>The wheel turned over the target; its default action scrolls.</summary>
        Wheel,

        /// <summary>The pointer came onto the target (it is the hit element now), bubbling; <see cref="PointerOut"/> left it.</summary>
        PointerOver,
        PointerOut,

        /// <summary>The pointer came into the element or a descendant (its hover chain gained it); not bubbling.</summary>
        PointerEnter,
        PointerLeave,

        /// <summary>The element gained the focus, after its <see cref="Focus"/>; bubbling. <see cref="FocusOut"/> follows <see cref="Blur"/>.</summary>
        FocusIn,
        FocusOut,

        /// <summary>The element took the pointer (<see cref="Interaction.SetPointerCapture"/>), before the next pointer event; bubbling.</summary>
        GotPointerCapture,

        /// <summary>The element lost the pointer: released by code, by the last button's release (after its pointerup), or by a cancel.</summary>
        LostPointerCapture,
    }

    /// <summary>
    /// The host's own code looking at a key before any document's elements do (Embedding-Requirements.md ER5,
    /// <see cref="Interaction.AddKeyFilter"/>): true takes the key, which then reaches no element and has no default action.
    /// </summary>
    public delegate bool UiKeyFilter(UiKey key, UiModifiers modifiers, int text, bool down);

    /// <summary>The keys the engine acts on; the rest arrive as <see cref="Other"/>, with their text when they have any.</summary>
    public enum UiKey : byte
    {
        Other,
        Tab,
        Enter,
        Escape,
        Space,
        Backspace,
        Delete,
        ArrowLeft,
        ArrowRight,
        ArrowUp,
        ArrowDown,
        Home,
        End,
        PageUp,
        PageDown,
    }

    [Flags]
    public enum UiModifiers : byte
    {
        None = 0,
        Shift = 1,
        Control = 2,
        Alt = 4,
        Meta = 8,
    }

    /// <summary>
    /// An event the engine dispatched: its target, the point in CSS pixels relative to the viewport, as the page sees it, and
    /// the button (DOM numbering: 0 primary, 1 middle, 2 secondary).
    /// </summary>
    public readonly record struct UiEvent(UiEventType Type, Element Target, double X, double Y, int Button);

    /// <summary>What code asked of an element (<see cref="Interaction.Called"/>): the DOM's <c>focus()</c>, <c>blur()</c> and <c>scrollIntoView()</c>.</summary>
    public enum UiCall : byte
    {
        Focus,
        Blur,
        ScrollIntoView,
    }

    /// <summary>
    /// Pointer and key input on a document (Interaction-Plan.md §4.2–§4.4, U3.1, U3.2): each event is hit-tested against the display
    /// list, the hover chain (the hit element and its ancestors) and the active chain follow it, the style engine is told
    /// which states changed, and the event goes to its target. The next <see cref="DocumentView.Update"/> shows the result.
    /// </summary>
    /// <remarks>
    /// Hit tests read the display list as last painted: between an event that restyles and the next frame, a move is
    /// tested against the frame on the screen, which is what the person sees. The engine's own default actions run here
    /// (focusing, following links) unless a listener prevents them (<see cref="Dispatch"/>). <see cref="Dispatched"/>
    /// reports each event, listened to or not.
    /// <para>
    /// Points and pan distances arrive in device px, the view's (<see cref="DocumentView.DeviceScale"/>); events reach the
    /// page in CSS px, divided once, in <see cref="Dispatch"/> (HiDPI-Plan.md §4). The engine's own distances (steps, slop)
    /// are CSS px, multiplied where used.
    /// </para>
    /// <para>
    /// Frames (Mirror-Plan.md N2): input over a shown frame's content box goes on to the interaction of its nested
    /// document (<see cref="DocumentFrames.InteractionOf"/>), in that viewport's coordinates, as Chromium routes it. The
    /// host sees boundary events on the frame element and nothing of what happens inside; a press inside keeps the pointer
    /// there until its release; keys go to the document holding the focus, whose frame element is then the host's
    /// <see cref="Focused"/> without <c>:focus</c>; Tab enters and leaves frames in order; scrolling chains out through the
    /// frame. Each nested interaction dispatches its own document's events; <see cref="Dispatched"/> reports them too.
    /// </para>
    /// </remarks>
    public sealed class Interaction
    {
        private readonly DocumentView view;
        private readonly StyleEngine style;

        public Interaction(DocumentView view, StyleEngine style)
        {
            (this.view, this.style) = (view, style);
            view.Interaction = this;
        }

        public const int PrimaryButton = 0;

        /// <summary>CSS pixels a wheel notch scrolls, and an arrow key (Interaction-Plan.md §4.6).</summary>
        public const int WheelStep = 60, ArrowStep = 40;

        /// <summary>A length of the engine's own, in CSS px, in the view's device px.</summary>
        private int Device(int css) => Layout.LayoutUnits.DevicePixels(css, view.DeviceScale);

        private Element _hovered, _active, _pressed, _focused, _focusWithin, _target;
        private bool _overText;
        /// <summary>The last input was the pointer's, not the keyboard's: code's focus then shows no <c>:focus-visible</c>.</summary>
        private bool _pointerModality;

        // A scrollbar thumb being dragged: its scroller, which way, and where the pointer and the offset were when it went down.
        private (Element Scroller, bool Vertical, int Pointer, int Offset, int Track, int Thumb)? _drag;

        /// <summary>Every event dispatched, in order; a frame's document's too, its point in that viewport's CSS px.</summary>
        public event Action<UiEvent> Dispatched;

        /// <summary>
        /// A link was followed (its default action, by a click or Enter): the <c>href</c> as written, for the viewer to load
        /// relative to the document. A link to a fragment of this document is not raised: it sets <c>:target</c> here.
        /// </summary>
        public event Action<string> NavigationRequested;

        /// <summary>
        /// Code called <see cref="RequestFocus"/>, <see cref="Blur"/> or <see cref="ScrollIntoView"/> on an element in the
        /// document, with the call's flag (<c>preventScroll</c>, <c>start</c>; false for a blur): raised after the call acted,
        /// whether or not it moved anything, for what repeats the app's calls elsewhere (a web mirror's viewers,
        /// Web-Mirror-Plan.md §4). The engine's own focusing and scrolling (input, Tab, a link to a fragment) raise nothing.
        /// </summary>
        public event Action<UiCall, Element, bool> Called;

        /// <summary>The pointer is a finger (the platform's touch gestures drive it), so its events say <c>touch</c>.</summary>
        public bool Touch { get; set; }

        /// <summary>
        /// The element with the focus; null when none has it (keys then go to the body). While a frame's nested document holds
        /// the focus, the frame element, as the DOM's <c>activeElement</c> (<see cref="InnermostFocused"/> is the one keys reach).
        /// </summary>
        public Element Focused => _focused;

        /// <summary>The focused element of whichever document holds the focus, this one's or a frame's: where keys go; null for none.</summary>
        public Element InnermostFocused => _focusFrame != null ? _focusFrame.InnermostFocused : _focused;

        /// <summary>The interaction of the document holding the focus: this one, or a frame's (Mirror-Plan.md N2).</summary>
        public Interaction FocusedInteraction => _focusFrame != null ? _focusFrame.FocusedInteraction : this;

        // Frames (Mirror-Plan.md N2). For a nested document: the view showing it and its frame element there. For any: the
        // frame's interaction the pointer is over, the one a press went into (it keeps the pointer until the release), and
        // the one holding the focus (then _focused is its frame element, without :focus).
        private DocumentView _hostView;
        private Element _owner;
        private Interaction _pointerFrame, _pressedFrame, _focusFrame;
        private int _pressedFrameButton;

        /// <summary>The interaction of the document this one's is shown in by a frame; null for a document of its own.</summary>
        private Interaction Parent => _hostView?.Interaction;

        /// <summary>Makes this the interaction of a document <paramref name="frame"/> shows in <paramref name="host"/>.</summary>
        internal void Nest(DocumentView host, Element frame) => (_hostView, _owner) = (host, frame);

        // The buttons down (a bit each), and the element holding the pointer and the one code asked for (Pointer Events §10).
        private int _buttons;
        private Element _capture, _pendingCapture;

        private UiKeyFilter[] _keyFilters = [];
        private uint _takenKeys;                                    // keys whose down a filter took: their up is taken too

        /// <summary>The view whose document this interaction drives.</summary>
        public DocumentView View => view;

        /// <summary>The element a fragment link or the document's URL named (<c>:target</c>), if any.</summary>
        public Element Target => _target;

        /// <summary>The element the pointer is over (its hover chain's start); null before the first move, or once it left.</summary>
        public Element Hovered => _hovered;

        /// <summary>
        /// The cursor keyword for where the pointer is (a <see cref="CssKeywords"/> atom): the hovered element's
        /// <c>cursor</c>, with <c>auto</c> resolved to <c>text</c> over text and <c>default</c> elsewhere (CSS UI 4 §5.1); over a
        /// frame's content, its nested document's. With images before it, this is their fallback (<see cref="CursorImages"/>).
        /// </summary>
        public int Cursor
        {
            get
            {
                if (_pointerFrame != null)
                    return _pointerFrame.Cursor;
                CssValue cursor = _hovered?.Style?.Cursor ?? default;
                int keyword = cursor.Data is CursorList list ? list.Fallback : cursor.Kind == CssValueKind.Keyword ? cursor.Keyword : CssKeywords.Auto;
                return keyword != CssKeywords.Auto ? keyword : _overText ? CssKeywords.Text : CssKeywords.Default;
            }
        }

        /// <summary>
        /// The images the hovered element's <c>cursor</c> names before its keyword, the first that can be shown winning
        /// (Mirror-Plan.md N9); over a frame's content, its nested document's. Null when it names none.
        /// </summary>
        public CursorList CursorImages => _pointerFrame != null ? _pointerFrame.CursorImages : _hovered?.Style?.Cursor.Data as CursorList;

        public void PointerMove(int x, int y)
        {
            if (_drag is { } drag)
            {
                // Captured by the thumb: the offset follows the pointer along the track, whatever is under it.
                (int rangeX, int rangeY) = view.Scroll.Range(drag.Scroller);
                int range = drag.Vertical ? rangeY : rangeX, moved = (drag.Vertical ? y : x) - drag.Pointer;
                int offset = drag.Offset + (int)((long)moved * range / Math.Max(1, drag.Track - drag.Thumb));
                (int ox, int oy) = view.Scroll.Offset(drag.Scroller);
                view.Scroll.ScrollTo(drag.Scroller, drag.Vertical ? ox : offset, drag.Vertical ? offset : oy);
                return;
            }
            ForgetRemoved();
            ApplyCapture(x, y);
            if (_capture != null)
            {
                // Over the capturing element, wherever the pointer is: boundary events as if it were there (Pointer Events §4.1.3.1).
                if (_pointerFrame != null)
                    LeaveFrame(x, y);
                MoveHover(_capture, x, y);
                Dispatch(UiEventType.PointerMove, _capture, x, y, -1);
                return;
            }
            if (_pressedFrame != null)
            {
                if (MapInto(_pressedFrame, x, y, out int px, out int py))
                    _pressedFrame.PointerMove(px, py);
                return;
            }
            if (_selecting != null)
            {
                PlaceCaret(_selecting, x, y, extend: true);              // captured by the text it is selecting
                return;
            }
            if (_selectingText && TextPositionAt(x, y) is { } reached)
                view.Selection.Select(view.Selection.Anchor, reached);  // and the move goes on to the page, as a browser's does
            Element target = Hover(x, y, out Interaction inner, out int fx, out int fy, frames: _pressed == null);
            if (inner != null)
            {
                inner.PointerMove(fx, fy);
                return;
            }
            if (_openSelect != null && _openSelect.HasOption(target) && target != _openSelect.Highlight)
            {
                _openSelect.Highlight = target;
                _openSelect.Element.MarkDirty(NodeFlags.PaintDirty);
            }
            Dispatch(UiEventType.PointerMove, target, x, y, -1);
        }

        public void PointerDown(int button, int x, int y)
        {
            ForgetRemoved();
            _pointerModality = true;
            _buttons |= 1 << button;
            if (_pressedFrame != null)
            {
                if (MapInto(_pressedFrame, x, y, out int px, out int py))
                    _pressedFrame.PointerDown(button, px, py);
                return;
            }
            HitResult hit = HitTest(x, y);
            if (button == PrimaryButton && hit.Part is HitPart.VerticalThumb or HitPart.HorizontalThumb)
            {
                bool vertical = hit.Part == HitPart.VerticalThumb;
                (int ox, int oy) = view.Scroll.Offset(hit.Element);
                int track = (vertical ? ClientHeight(hit.Element) : ClientWidth(hit.Element)) - 2 * Device(ScrollState.ThumbInset);
                _drag = (hit.Element, vertical, vertical ? y : x, vertical ? oy : ox, track, vertical ? hit.Rect.Height : hit.Rect.Width);
                return;
            }
            Element target = Hover(x, y, out Interaction inner, out int fx, out int fy, frames: _pressed == null);
            if (inner != null)
            {
                // A press in a frame's content: the frame is active here, and its document takes the press and the pointer until the release.
                CloseSelect();
                if (button == PrimaryButton)
                    SetChain(ref _active, target, ElementState.Active);
                (_pressedFrame, _pressedFrameButton) = (inner, button);
                inner.PointerDown(button, fx, fy);
                return;
            }
            FormControl closed = null;
            if (_openSelect != null)
            {
                // The open list takes the press: an option is chosen; anywhere else closes the list, and the press goes on.
                FormControl open = _openSelect;
                CloseSelect();
                if (open.HasOption(target))
                {
                    if (button == PrimaryButton && !FormControl.OptionDisabled(target))
                        ChooseOption(open, target);
                    return;
                }
                closed = open;
            }
            if (button == PrimaryButton)
            {
                SetChain(ref _active, target, ElementState.Active);
                _pressed = target;
            }
            bool proceed = Dispatch(UiEventType.PointerDown, target, x, y, button);
            if (button == PrimaryButton && proceed)
            {
                // HTML's focusing steps on a press: the nearest focusable, or none. A text control shows its focus however it got it.
                Element focus = FocusableAncestor(target);
                if (focus == null)
                    TakeDocumentFocus();                                // a press in a frame's document focuses the document
                bool text = focus != null && FormControl.Of(focus)?.IsText == true;
                Focus(focus, visible: text);
                if (focus != null && FormControl.Of(focus) is { Kind: ControlKind.Select } select && select != closed)
                    OpenSelect(select);
                long now = Clock();
                int slop = Device(DoubleClickSlop);
                bool second = now - _lastPress.Time <= DoubleClickMilliseconds && Math.Abs(x - _lastPress.X) <= slop && Math.Abs(y - _lastPress.Y) <= slop;
                _lastPress = second ? (long.MinValue / 2, 0, 0) : (now, x, y);
                if (text)
                {
                    view.Selection.Clear();                             // a field's selection is its own; the page's goes
                    FormControl control = FormControl.Of(focus);
                    if (second)
                    {
                        (int start, int end) = control.WordAt(PositionAt(control, x, y));
                        control.SelectRange(start, end);
                    }
                    else
                    {
                        PlaceCaret(control, x, y, extend: false);
                        _selecting = control;
                    }
                }
                else if (!InControl(target))
                    PressText(x, y, second);
            }
        }

        /// <summary>A button went up; <paramref name="click"/> false for a touch that was dragged, which is no tap.</summary>
        public void PointerUp(int button, int x, int y, bool click = true)
        {
            _buttons &= ~(1 << button);
            if (_drag != null && button == PrimaryButton)
            {
                _drag = null;
                Hover(x, y);
                return;
            }
            ForgetRemoved();
            ApplyCapture(x, y);
            if (_capture != null)
            {
                CapturedUp(button, x, y, click);
                return;
            }
            if (_pressedFrame != null)
            {
                Interaction pressed = _pressedFrame;
                if (button == _pressedFrameButton)
                {
                    _pressedFrame = null;
                    if (button == PrimaryButton)
                        SetChain(ref _active, null, ElementState.Active);
                }
                if (MapInto(pressed, x, y, out int px, out int py))
                    pressed.PointerUp(button, px, py, click);
                return;
            }
            if (button == PrimaryButton)
                (_selecting, _selectingText) = (null, false);
            Element target = Hover(x, y, out Interaction inner, out int fx, out int fy);
            if (inner != null)
            {
                // Pressed here, released over a frame's content: the release is the nested document's, and no click is anyone's.
                if (button == PrimaryButton)
                {
                    SetChain(ref _active, null, ElementState.Active);
                    _pressed = null;
                }
                inner.PointerUp(button, fx, fy, click);
                return;
            }
            Dispatch(UiEventType.PointerUp, target, x, y, button);
            if (button != PrimaryButton)
                return;
            SetChain(ref _active, null, ElementState.Active);
            Element clicked = _pressed != null && target != null ? CommonAncestor(_pressed, target) : null;
            _pressed = null;
            if (clicked != null && click)
                Click(clicked, x, y);
        }

        /// <summary>
        /// A key went down. Tab and Shift+Tab move the focus along the sequential order; Enter activates a focused link or
        /// button; Space a focused button on its release (HTML §6.6, §4.10.6).
        /// </summary>
        public void KeyDown(UiKey key, UiModifiers modifiers, int text = 0)
        {
            ForgetRemoved();
            _pointerModality = false;
            if (Filtered(key, modifiers, text, down: true))
            {
                _takenKeys |= 1u << (int)key;
                return;
            }
            if (_focusFrame != null)
            {
                _focusFrame.KeyDown(key, modifiers, text);
                return;
            }
            Element target = _focused ?? KeyTarget();
            if (key == UiKey.Space)
                _spacePressed = null;
            if (!Dispatch(UiEventType.KeyDown, target, button: (int)key, key: key, modifiers: modifiers, text: text))
                return;                                                 // a listener prevented the key's default action
            bool enabled = _focused != null && !_focused.IsDisabled;
            if (enabled && FormControl.Of(_focused) is { Kind: ControlKind.Select } select && SelectKey(select, key, modifiers))
                return;
            if (key == UiKey.Tab && (modifiers & (UiModifiers.Control | UiModifiers.Alt | UiModifiers.Meta)) == 0)
                Tab(_focused, backwards: (modifiers & UiModifiers.Shift) != 0);
            else if (enabled && FormControl.Of(_focused) is { IsText: true } editing)
                Edit(editing, key, modifiers, text);
            else if ((modifiers & UiModifiers.Control) != 0 && text is 'a' or 'A' or 'c' or 'C' && (_focused == null || FormControl.Of(_focused)?.IsText != true))
                SelectionKey(text);
            else if (key == UiKey.Enter && _focused != null && (_focused.IsLink || _focused.Tag == KnownAtoms.Button || FormControl.Of(_focused)?.Kind == ControlKind.InputButton))
                Click(_focused, 0, 0);
            else if (key == UiKey.Space && _focused != null && IsSpaceActivated(_focused))
                _spacePressed = _focused;                               // activated on the release, if still focused
            else if (_focused == null || FormControl.Of(_focused)?.IsText != true)
                ScrollByKey(key, modifiers);                            // a text field keeps its editing keys
        }

        /// <summary>The element Space went down on, unprevented: its release activates it if it still has the focus.</summary>
        private Element _spacePressed;

        /// <summary>Where keys go with nothing focused: the body, as Chromium sends them, else the root.</summary>
        private Element KeyTarget()
        {
            Element root = view.Document.DocumentElement;
            for (Element e = root?.FirstElementChild; e != null; e = e.NextElementSibling)
            {
                if (e.Tag == KnownAtoms.Body)
                    return e;
            }
            return root;
        }

        /// <summary>
        /// Moves the focus along the sequential order from <paramref name="from"/> (Mirror-Plan.md N2): into a frame's document
        /// at its first (or last) element, and past this document's last out to the element after its frame in the host's.
        /// </summary>
        private void Tab(Element from, bool backwards)
        {
            Element next = NextInOrder(from, backwards);
            if (next == null && Parent is { } parent)
                parent.Tab(_owner, backwards);                          // the frame's own blur and focusout fire there
            else
                TabTo(next, backwards);
        }

        private void TabTo(Element next, bool backwards)
        {
            if (next != null && view.Frames.InteractionOf(next) is { } inner)
            {
                inner.FollowParent();
                inner.TakeDocumentFocus();                              // the host's focused element blurs first, as Chromium orders it
                Element first = inner.NextInOrder(null, backwards);
                if (first != null)
                    inner.TabTo(first, backwards);                      // else the document itself holds the focus, as Chromium's does
                return;
            }
            Focus(next, visible: true);
            if (_focused != null && FormControl.Of(_focused) is { IsText: true } tabbed)
                tabbed.SelectRange(0, tabbed.Value.Length);             // focus by Tab selects the text, as browsers do
        }

        /// <summary>Adds a filter that sees every key before any document's elements, a nested one's included (ER5); filters run in the order added.</summary>
        public void AddKeyFilter(UiKeyFilter filter)
        {
            ArgumentNullException.ThrowIfNull(filter);
            _keyFilters = [.. _keyFilters, filter];
        }

        public void RemoveKeyFilter(UiKeyFilter filter)
        {
            int index = Array.IndexOf(_keyFilters, filter);
            if (index >= 0)
                _keyFilters = [.. _keyFilters[..index], .. _keyFilters[(index + 1)..]];
        }

        private bool Filtered(UiKey key, UiModifiers modifiers, int text, bool down)
        {
            foreach (UiKeyFilter filter in _keyFilters)
            {
                if (filter(key, modifiers, text, down))
                    return true;
            }
            return false;
        }

        // ---- a select's list (HTML §4.10.7, as Chromium's drop-down behaves) ----

        private FormControl _openSelect;

        /// <summary>The select whose list is open, if any: it is painted over the page and takes the next press.</summary>
        public FormControl OpenedSelect => _openSelect;

        private void OpenSelect(FormControl select)
        {
            if (select.NextOption(null) == null)
                return;
            _openSelect = select;
            select.Open = true;
            select.Highlight = select.SelectedOption;
            select.Element.MarkDirty(NodeFlags.PaintDirty);
        }

        private void CloseSelect()
        {
            if (_openSelect == null)
                return;
            _openSelect.Open = false;
            _openSelect.Element.MarkDirty(NodeFlags.PaintDirty);
            _openSelect = null;
        }

        /// <summary>Chooses <paramref name="option"/>; a new choice fires input and change, as a person's does.</summary>
        private void ChooseOption(FormControl select, Element option)
        {
            if (option == select.SelectedOption)
                return;
            select.Choose(option);
            Dispatch(UiEventType.Input, select.Element, 0, 0, -1);
            Dispatch(UiEventType.Change, select.Element, 0, 0, -1);
        }

        /// <summary>
        /// A key on a focused select; whether it was the select's. Closed, the arrows, Home and End choose (firing change),
        /// and Space, Enter, Alt+Down open the list; open, they move its highlight, Enter or Space chooses it, Escape closes,
        /// and Tab closes and moves on.
        /// </summary>
        private bool SelectKey(FormControl select, UiKey key, UiModifiers modifiers)
        {
            bool open = _openSelect == select;
            if (key == UiKey.ArrowDown && (modifiers & UiModifiers.Alt) != 0 && !open || (!open && key is UiKey.Space or UiKey.Enter))
            {
                OpenSelect(select);
                return true;
            }
            if (open && key is UiKey.Enter or UiKey.Space or UiKey.Escape or UiKey.Tab)
            {
                Element highlighted = select.Highlight;
                CloseSelect();
                if (key != UiKey.Escape && highlighted != null && !FormControl.OptionDisabled(highlighted))
                    ChooseOption(select, highlighted);
                return key != UiKey.Tab;
            }
            if (key is not (UiKey.Home or UiKey.End or UiKey.ArrowDown or UiKey.ArrowUp))
                return false;
            Element from = key is UiKey.Home or UiKey.End ? null : open ? select.Highlight : select.SelectedOption;
            if (from == null && key == UiKey.ArrowUp)
                return true;                                            // from no option, Up goes nowhere and Down to the first
            bool forward = key is UiKey.Home or UiKey.ArrowDown;
            Element next = Step(from);
            while (next != null && FormControl.OptionDisabled(next))
                next = Step(next);
            if (next != null)
            {
                if (open)
                {
                    select.Highlight = next;
                    select.Element.MarkDirty(NodeFlags.PaintDirty);
                }
                else
                    ChooseOption(select, next);
            }
            return true;

            Element Step(Element option) => forward ? select.NextOption(option) : select.PreviousOption(option);
        }

        // A text control whose selection the primary button is dragging, and the last press, for double clicks.
        private FormControl _selecting;
        private (long Time, int X, int Y) _lastPress = (long.MinValue / 2, 0, 0);

        /// <summary>The primary button is dragging the document's selection (<see cref="DocumentView.Selection"/>).</summary>
        private bool _selectingText;

        /// <summary>The longest time between the presses of a double click, and how far apart they may be, in CSS pixels.</summary>
        public const int DoubleClickMilliseconds = 500, DoubleClickSlop = 4;

        /// <summary>
        /// Puts a text control's caret (or the selection's focus, with <paramref name="extend"/>) at the character boundary
        /// nearest the point: on the line the point is on (the nearest line above or below the text), past the half of
        /// the character it is over. The point is mapped through where the control is painted and its scrolled text.
        /// </summary>
        private void PlaceCaret(FormControl control, int x, int y, bool extend)
        {
            control.Select(PositionAt(control, x, y), extend);
            _caretSince = Clock();
        }

        /// <summary>The position in the control's value nearest the point; a masked field's bullets mapped back to its characters.</summary>
        private int PositionAt(FormControl control, int x, int y)
        {
            Layout.LayoutBox box = view.Layout.BoxFor(control.Element);
            PixelRect? painted = null;
            foreach (HitRegion region in view.List.HitRegions)
            {
                if (region.Element == control.Element && region.Part == HitPart.Box)
                    painted = region.Rect;
            }
            // Scrolled out of the viewport since the press, so not painted: where it would be.
            if (painted == null && view.TryGetClientRect(control.Element, out Layout.LayoutRect client))
                painted = PixelRect.Snap(client.X, client.Y, client.Width, client.Height);
            if (box == null || painted == null || box.Children.Count == 0 || box.Children[0].Placeholder)
                return control.Value.Length;
            (int scrollX, int scrollY) = control.Kind == ControlKind.TextArea ? view.Scroll.Offset(control.Element) : (control.ScrollX, 0);
            int lx = (x - painted.Value.X + scrollX) * Layout.LayoutUnits.PerPixel, ly = (y - painted.Value.Y + scrollY) * Layout.LayoutUnits.PerPixel;
            ReadOnlySpan<Layout.TextFragment> fragments = box.Children[0].Fragments;
            if (fragments.Length == 0)
                return 0;
            int line = 0;
            while (line < fragments.Length - 1 && ly >= fragments[line].Rect.Y + fragments[line].Rect.Height)
                line++;
            int lineY = fragments[line].Rect.Y;
            int best = control.ShownText.Length, bestDistance = int.MaxValue;
            foreach (Layout.TextFragment fragment in fragments)
            {
                if (fragment.Rect.Y != lineY)
                    continue;
                // Each boundary of the fragment, measured as the caret would be drawn there.
                float pen = 0;
                int first = fragment.Glyphs.Count > 0 ? fragment.Glyphs[0].Cluster : 0;
                for (int i = 0; ; i++)
                {
                    int boundaryX = fragment.Rect.X + Layout.LayoutUnits.FromPixels(pen);
                    int position = fragment.Start + (i < fragment.Glyphs.Count ? fragment.Glyphs[i].Cluster - first : fragment.End - fragment.Start);
                    int distance = Math.Abs(lx - boundaryX);
                    if (distance < bestDistance && position <= fragment.End)
                        (best, bestDistance) = (position, distance);
                    if (i >= fragment.Glyphs.Count)
                        break;
                    pen += fragment.Glyphs[i].Advance;
                }
            }
            return control.FromShown(best);
        }

        /// <summary>Whether <paramref name="element"/> is or is in a form control or button, whose text a press does not select.</summary>
        private static bool InControl(Element element)
        {
            for (Element e = element; e != null; e = e.Parent as Element)
            {
                if (e.Tag == KnownAtoms.Button || FormControl.Of(e) != null)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// A primary press outside controls (Browser-Requirements.md WR29): the document's selection starts at the text nearest
        /// the point, empty until a drag extends it; a double click selects the word there; no text painted clears it.
        /// </summary>
        private void PressText(int x, int y, bool second)
        {
            if (TextPositionAt(x, y) is not { } at)
            {
                view.Selection.Clear();
                return;
            }
            if (!second)
            {
                view.Selection.Select(at, at);
                _selectingText = true;
                return;
            }
            string data = at.Node.Data;
            int offset = at.Offset;
            if (offset > 0 && (offset >= data.Length || !char.IsLetterOrDigit(data[offset])) && char.IsLetterOrDigit(data[offset - 1]))
                offset--;                                               // past the word's last half: the word, not what follows
            (int start, int end) = DocumentSelection.WordAt(data, offset);
            view.Selection.Select(new TextPosition(at.Node, start), new TextPosition(at.Node, end));
        }

        /// <summary>
        /// The text boundary nearest the point among the text painted last outside controls: in the fragment holding the point,
        /// else the one nearest it, lines first (the nearest line, then along it), past the half of the character it is over.
        /// Null when no text is painted. Points are as painted, transforms not undone.
        /// </summary>
        private TextPosition? TextPositionAt(int x, int y)
        {
            List<Painter.TextHit> hits = view.TextHits;
            List<HitRegion> regions = view.List.HitRegions;
            int best = -1;
            long bestDistance = long.MaxValue;
            for (int i = 0; i < hits.Count; i++)
            {
                if (hits[i].Region >= regions.Count)
                    continue;
                PixelRect r = regions[hits[i].Region].Rect;
                long dy = y < r.Y ? r.Y - y : y >= r.Y + r.Height ? y - (r.Y + r.Height) + 1 : 0;
                long dx = x < r.X ? r.X - x : x >= r.X + r.Width ? x - (r.X + r.Width) + 1 : 0;
                long distance = (dy << 32) + dx;
                if (distance <= bestDistance)                           // a tie goes to the later: painted over the earlier
                    (best, bestDistance) = (i, distance);
            }
            if (best < 0)
                return null;
            Painter.TextHit hit = hits[best];
            Layout.LayoutBox box = hit.Box;
            if (box.Text is not { } node || hit.Fragment >= box.Fragments.Length)
                return null;
            Layout.TextFragment fragment = box.Fragments[hit.Fragment];
            int lx = x * Layout.LayoutUnits.PerPixel - hit.X;
            ReadOnlySpan<Layout.TextGlyph> glyphs = fragment.Glyphs;
            int first = glyphs.Length > 0 ? glyphs[0].Cluster : 0, shown = DocumentSelection.CollapsedLength(node.Data, box.WhiteSpace, fragment.Start, fragment.End);
            int nearest = 0, nearestDistance = int.MaxValue;
            float pen = 0;
            for (int i = 0; ; i++)
            {
                int boundary = i < glyphs.Length ? glyphs[i].Cluster - first : shown;
                int distance = Math.Abs(lx - (fragment.Rect.X + Layout.LayoutUnits.FromPixels(pen)));
                if (distance < nearestDistance && boundary <= shown)
                    (nearest, nearestDistance) = (boundary, distance);
                if (i >= glyphs.Length)
                    break;
                pen += glyphs[i].Advance;
            }
            return new TextPosition(node, DocumentSelection.Uncollapsed(node.Data, box.WhiteSpace, fragment.Start, fragment.End, nearest));
        }

        /// <summary>Ctrl+A and Ctrl+C with no text control focused: select the body's text, copy the document's selection.</summary>
        private void SelectionKey(int text)
        {
            if (text is 'c' or 'C')
            {
                if (!view.Selection.IsEmpty)
                    Clipboard.WriteText(view.Selection.Text());
                return;
            }
            TextNode first = null, last = null;
            Element body = KeyTarget();
            if (body == null)
                return;
            Node after = body.NextSibling;
            for (Node a = body.Parent; after == null && a != null; a = a.Parent)
                after = a.NextSibling;
            for (Node n = body.FirstChild; n != null && n != after; n = DocumentSelection.Next(n))
            {
                if (n is TextNode t && t.Data.Length > 0)
                    (first, last) = (first ?? t, t);
            }
            if (first != null)
                view.Selection.Select(new TextPosition(first, 0), new TextPosition(last, last.Data.Length));
        }

        private static UiClipboard s_clipboard = new ProcessClipboard();

        /// <summary>
        /// The clipboard Ctrl+C, X and V use, shared by every document in the process (§4.7): the platform's, which the host
        /// sets when it opens one, else one in the process. Null sets a new <see cref="ProcessClipboard"/>.
        /// </summary>
        public static UiClipboard Clipboard
        {
            get => s_clipboard;
            set => s_clipboard = value ?? new ProcessClipboard();
        }

        /// <summary>How long the caret blinks after the last key or move (then it stays on, and the page goes idle), and each phase.</summary>
        public const int BlinkMilliseconds = 10_000, BlinkPhaseMilliseconds = 500;

        /// <summary>The time in milliseconds the caret's blink follows; tests drive their own.</summary>
        public Func<long> Clock { get; set; } = () => Environment.TickCount64;

        private long _caretSince;
        private string _valueAtFocus;

        /// <summary>
        /// A key in a focused text control (Interaction-Plan.md §4.7): text replaces the selection; Backspace and Delete
        /// remove it or a character (a word with Ctrl); the arrows move the caret (by words with Ctrl, extending the
        /// selection with Shift); Home and End go to the line's ends (the text's with Ctrl), Up and Down to the lines
        /// around in a text area; Enter breaks a text area's line and commits a field's value (its change); Ctrl+A, C, X and V select all, copy, cut and paste.
        /// </summary>
        private void Edit(FormControl control, UiKey key, UiModifiers modifiers, int text)
        {
            bool shift = (modifiers & UiModifiers.Shift) != 0, control_ = (modifiers & UiModifiers.Control) != 0;
            string before = control.Value;
            int focus = control.Focus;
            if (control_ && text is 'a' or 'A')
                control.SelectRange(0, before.Length);
            else if (control_ && text is 'c' or 'C' or 'x' or 'X')
            {
                if (control.HasSelection && !control.Masked)
                {
                    Clipboard.WriteText(control.SelectedText);
                    if (text is 'x' or 'X')
                        control.Insert("");
                }
            }
            else if (control_ && text is 'v' or 'V')
            {
                ValueTask<string> read = Clipboard.ReadTextAsync();
                if (!read.IsCompletedSuccessfully)
                {
                    _ = PasteWhenRead(control, read);
                    return;
                }
                control.Insert(PastedText(read.Result));
            }
            else if (text != 0 && (modifiers & (UiModifiers.Control | UiModifiers.Alt | UiModifiers.Meta)) == 0 && text >= ' ')
                control.Insert(char.ConvertFromUtf32(text));
            else
            {
                switch (key)
                {
                    case UiKey.Enter when control.Kind == ControlKind.TextArea:
                        control.Insert("\n");
                        break;
                    case UiKey.Enter:
                        if (control.Value != _valueAtFocus)
                        {
                            _valueAtFocus = control.Value;
                            Dispatch(UiEventType.Change, control.Element, 0, 0, -1);
                        }
                        return;
                    case UiKey.Backspace:
                        control.Delete(forward: false, word: control_);
                        break;
                    case UiKey.Delete:
                        control.Delete(forward: true, word: control_);
                        break;
                    case UiKey.ArrowLeft or UiKey.ArrowRight:
                    {
                        bool right = key == UiKey.ArrowRight;
                        int to = control.HasSelection && !shift && !control_ ? (right ? control.SelectionEnd : control.SelectionStart)
                            : control_ ? (right ? control.NextWord(focus) : control.PreviousWord(focus))
                            : right ? control.NextCharacter(focus) : control.PreviousCharacter(focus);
                        control.Select(to, extend: shift);
                        break;
                    }
                    case UiKey.Home or UiKey.End:
                    {
                        (int start, int end) = control_ ? (0, before.Length) : control.LineAt(focus);
                        control.Select(key == UiKey.Home ? start : end, extend: shift);
                        break;
                    }
                    case UiKey.ArrowUp or UiKey.ArrowDown:
                    {
                        // Up and Down keep the column in characters: line by line in a text area, to the ends in a field.
                        (int start, int end) = control.LineAt(focus);
                        int column = focus - start, to;
                        if (key == UiKey.ArrowUp)
                            to = start == 0 ? 0 : Math.Min(control.LineAt(start - 1).Start + column, start - 1);
                        else if (end >= before.Length)
                            to = before.Length;
                        else
                        {
                            (int nextStart, int nextEnd) = control.LineAt(end + 1);
                            to = Math.Min(nextStart + column, nextEnd);
                        }
                        control.Select(to, extend: shift);
                        break;
                    }
                    default:
                        return;
                }
            }
            _caretSince = Clock();
            if (control.Value != before)
                Dispatch(UiEventType.Input, control.Element, 0, 0, -1);
        }

        /// <summary>A paste whose read completes later (a system clipboard's pipe): inserted if the control still has the focus then.</summary>
        private async Task PasteWhenRead(FormControl control, ValueTask<string> read)
        {
            string text;
            try
            {
                text = await read;
            }
            catch (Exception)
            {
                return;                                                 // the platform could not read it: nothing is pasted
            }
            if (_focused != control.Element || !control.Element.IsConnected || control.Element.IsDisabled)
                return;
            string before = control.Value;
            control.Insert(PastedText(text));
            _caretSince = Clock();
            if (control.Value != before)
                Dispatch(UiEventType.Input, control.Element, 0, 0, -1);
        }

        /// <summary>Line breaks as the engine's text holds them: another app's CRLF and CR become LF.</summary>
        private static string PastedText(string text) => (text ?? "").ReplaceLineEndings("\n");

        /// <summary>
        /// Advances the focused text control's caret blink (Interaction-Plan.md §4.7); returns the milliseconds until it next
        /// changes, or -1 when it does not blink now, so the viewer waits no longer than that and an idle page stays idle.
        /// </summary>
        public int Tick()
        {
            ForgetRemoved();
            if (_focusFrame != null)
                return _focusFrame.Tick();
            if (_focused == null || FormControl.Of(_focused) is not { IsText: true } control)
                return -1;
            long elapsed = Clock() - _caretSince;
            bool on = elapsed >= BlinkMilliseconds || elapsed / BlinkPhaseMilliseconds % 2 == 0;
            if (on != control.CaretVisible)
            {
                control.CaretVisible = on;
                control.Element.MarkDirty(NodeFlags.PaintDirty);
            }
            return elapsed >= BlinkMilliseconds ? -1 : (int)(BlinkPhaseMilliseconds - elapsed % BlinkPhaseMilliseconds);
        }

        public void KeyUp(UiKey key, UiModifiers modifiers)
        {
            ForgetRemoved();
            uint bit = 1u << (int)key;
            bool taken = (_takenKeys & bit) != 0;
            _takenKeys &= ~bit;
            if (Filtered(key, modifiers, 0, down: false) || taken)
                return;
            if (_focusFrame != null)
            {
                _focusFrame.KeyUp(key, modifiers);
                return;
            }
            Element pressed = key == UiKey.Space ? _spacePressed : null;
            if (key == UiKey.Space)
                _spacePressed = null;
            Element target = _focused ?? KeyTarget();
            if (!Dispatch(UiEventType.KeyUp, target, button: (int)key, key: key, modifiers: modifiers))
                return;
            if (pressed != null && pressed == _focused)
                Click(_focused, 0, 0);
        }

        /// <summary>
        /// Gives <paramref name="element"/> the focus (null: nobody), with <c>:focus-visible</c> when <paramref name="visible"/>
        /// (focus moved by the keyboard, HTML's heuristic); <c>:focus-within</c> follows on its ancestors.
        /// </summary>
        public void Focus(Element element, bool visible) => SetFocus(element, visible, scroll: visible);

        /// <summary>
        /// Focus from code, as HTML's <c>focus()</c>: <paramref name="element"/> takes the focus if it is focusable and
        /// rendered (layout brought up to date first), and is scrolled into view unless <paramref name="preventScroll"/>.
        /// It shows <c>:focus-visible</c> as browsers decide: always for a text control, otherwise unless the pointer was
        /// the last input. Returns whether it has the focus.
        /// </summary>
        public bool RequestFocus(Element element, bool preventScroll = false)
        {
            view.EnsureLayout();
            ForgetRemoved();
            if (element == null || !element.IsConnected)
                return false;
            bool focusable = IsFocusable(element);
            if (focusable)
                SetFocus(element, FormControl.Of(element) is { IsText: true } || !_pointerModality, scroll: !preventScroll);
            Called?.Invoke(UiCall.Focus, element, preventScroll);
            return focusable;
        }

        /// <summary>Takes the focus from <paramref name="element"/>, as HTML's <c>blur()</c>; nothing when it does not have it.</summary>
        public void Blur(Element element)
        {
            if (element != null && element == _focused)
                SetFocus(null, false, scroll: false);
            if (element is { IsConnected: true })
                Called?.Invoke(UiCall.Blur, element, false);
        }

        private void SetFocus(Element element, bool visible, bool scroll)
        {
            ForgetRemoved();                                            // focus from code may follow a removal with no input between
            if (element == _focused && _focusFrame == null)
            {
                if (element != null && element.SetState(ElementState.FocusVisible, visible))
                    style.StateChanged(element, ElementState.FocusVisible);
                return;
            }
            if (element != null)
                TakeDocumentFocus();
            if (_openSelect != null && _openSelect.Element == _focused)
                CloseSelect();
            LoseFocused();
            _focused = element;
            SetChain(ref _focusWithin, element, ElementState.FocusWithin);
            if (element == null)
                return;
            element.SetState(ElementState.Focus, true);
            element.SetState(ElementState.FocusVisible, visible);
            if (FormControl.Of(element) is { IsText: true } entered)
            {
                _valueAtFocus = entered.Value;
                _caretSince = Clock();
                entered.Element.MarkDirty(NodeFlags.PaintDirty);
            }
            style.StateChanged(element, ElementState.Focus | ElementState.FocusVisible);
            Dispatch(UiEventType.Focus, element, 0, 0, -1);
            Dispatch(UiEventType.FocusIn, element, 0, 0, -1);
            if (scroll)
            {
                Reveal(element, start: false);
                for (Interaction inner = this; inner.Parent is { } parent; inner = parent)
                    parent.Reveal(inner._owner, start: false);          // the frames around it too, as Chromium scrolls them
            }
        }

        /// <summary>
        /// The focused element loses the focus, with its change, blur and focusout; when a frame's document held it, that
        /// document's element does, and the frame element fires nothing (Chromium). <c>_focused</c> is left for the caller.
        /// </summary>
        private void LoseFocused()
        {
            if (_focusFrame != null)
            {
                Interaction inner = _focusFrame;
                _focusFrame = null;
                inner.LoseFocused();
                inner._focused = null;
                inner.SetChain(ref inner._focusWithin, null, ElementState.FocusWithin);
                return;
            }
            if (_focused == null)
                return;
            Element old = _focused;
            if (old.SetState(ElementState.Focus | ElementState.FocusVisible, false))
                style.StateChanged(old, ElementState.Focus | ElementState.FocusVisible);
            if (FormControl.Of(old) is { IsText: true } left)
            {
                left.Element.MarkDirty(NodeFlags.PaintDirty);            // its caret and selection go
                if (left.Value != _valueAtFocus)
                    Dispatch(UiEventType.Change, old, 0, 0, -1);         // HTML commits a text control's value as it loses the focus
            }
            Dispatch(UiEventType.Blur, old, 0, 0, -1);
            Dispatch(UiEventType.FocusOut, old, 0, 0, -1);
        }

        /// <summary>
        /// This document takes the focus from the documents around it (Mirror-Plan.md N2): each host's focused element, or
        /// the document another of its frames shows, loses it, outermost first, and the frame showing this one becomes the
        /// host's <see cref="Focused"/>, matching neither <c>:focus</c> nor <c>:focus-within</c>, as in Chromium while the
        /// focus is inside a frame.
        /// </summary>
        private void TakeDocumentFocus()
        {
            if (Parent is not { } parent || parent._focusFrame == this && parent.HoldsDocumentFocus)
                return;
            parent.TakeDocumentFocus();
            if (parent._openSelect != null)
                parent.CloseSelect();
            parent.LoseFocused();
            parent._focused = _owner;
            parent._focusFrame = this;
            parent.SetChain(ref parent._focusWithin, null, ElementState.FocusWithin);
        }

        /// <summary>Whether this document holds the focus: it has no host, or each host's focus is in the frame showing it.</summary>
        private bool HoldsDocumentFocus => Parent is not { } parent || parent._focusFrame == this && parent.HoldsDocumentFocus;

        /// <summary>Makes the element whose id is <paramref name="fragment"/> the <c>:target</c> (none when there is no such element).</summary>
        public void SetTarget(string fragment)
        {
            Element next = string.IsNullOrEmpty(fragment) ? null : view.Document.GetElementById(fragment);
            if (next == _target)
                return;
            if (_target != null && _target.SetState(ElementState.Target, false))
                style.StateChanged(_target, ElementState.Target);
            _target = next;
            if (next != null && next.SetState(ElementState.Target, true))
                style.StateChanged(next, ElementState.Target);
            if (next != null)
                Reveal(next, start: true);
        }

        /// <summary>
        /// A click and its default action (HTML's activation behaviour), from the target outwards: a checkbox toggles, a radio
        /// button is checked (and the others of its name not), a label passes the click on to its control, a link is followed.
        /// A checkbox or radio button changes before the click's listeners run and back if one cancels it (HTML §4.10.5.1,
        /// legacy-pre-activation behaviour), then fires <c>input</c> and <c>change</c>. A disabled control, or what it holds
        /// (a disabled button's text), gets no click at all.
        /// </summary>
        private void Click(Element target, int x, int y)
        {
            Element activated = null;
            for (Element e = target; e != null; e = FlatTree.ParentElement(e))
            {
                if (e.IsDisabled)
                    return;
                if (activated == null && (FormControl.Of(e) is { Kind: ControlKind.Checkbox or ControlKind.Radio } || e.IsLink
                    || e.Tag == KnownAtoms.Label && LabelledControl(e) is { } labelled && labelled != target && !IsInside(target, labelled)))
                    activated = e;
            }
            FormControl toggled = activated != null && FormControl.Of(activated) is { Kind: ControlKind.Checkbox or ControlKind.Radio } control ? control : null;
            bool was = toggled?.Checked ?? false;
            if (toggled != null)
                toggled.Checked = toggled.Kind == ControlKind.Checkbox ? !was : true;
            if (!Dispatch(UiEventType.Click, target, x, y, PrimaryButton))
            {
                if (toggled != null)
                    toggled.Checked = was;                              // legacy-canceled-activation behaviour
                return;                                                 // no activation: a link not followed
            }
            if (toggled != null)
            {
                if (toggled.Checked != was)
                {
                    Dispatch(UiEventType.Input, toggled.Element, 0, 0, -1);
                    Dispatch(UiEventType.Change, toggled.Element, 0, 0, -1);
                }
                return;
            }
            if (activated == null)
                return;
            if (activated.Tag == KnownAtoms.Label && LabelledControl(activated) is { } control2)
            {
                if (IsFocusable(control2))
                    Focus(control2, visible: FormControl.Of(control2)?.IsText == true);
                Click(control2, x, y);
                return;
            }
            string href = activated.GetAttribute(KnownAtoms.Href);
            if (href.StartsWith('#'))
                SetTarget(Uri.UnescapeDataString(href.Substring(1)));
            else
                NavigationRequested?.Invoke(href);
        }

        private void Check(FormControl control, bool on)
        {
            if (control.Checked == on)
                return;
            control.Checked = on;
            Dispatch(UiEventType.Change, control.Element, 0, 0, -1);
        }

        /// <summary>A label's control (HTML §4.10.4): the labelable element its <c>for</c> names, else the first labelable one inside it.</summary>
        private Element LabelledControl(Element label)
        {
            if (label.GetAttribute(KnownAtoms.For) is { } id)
                return view.Document.GetElementById(id) is { IsLabelable: true } named ? named : null;
            return FirstControl(label);

            static Element FirstControl(Element e)
            {
                for (Element child = e.FirstElementChild; child != null; child = child.NextElementSibling)
                {
                    if (child.IsLabelable)
                        return child;
                    if (FirstControl(child) is { } inner)
                        return inner;
                }
                return null;
            }
        }

        private static bool IsInside(Element element, Element ancestor)
        {
            for (Element e = element; e != null; e = FlatTree.ParentElement(e))
            {
                if (e == ancestor)
                    return true;
            }
            return false;
        }

        /// <summary>Space activates buttons, checkboxes and radio buttons, on its release.</summary>
        private static bool IsSpaceActivated(Element e)
            => e.Tag == KnownAtoms.Button || FormControl.Of(e)?.Kind is ControlKind.InputButton or ControlKind.Checkbox or ControlKind.Radio;

        /// <summary>The element's tabindex attribute as an integer, or null when it has none (or not a valid one).</summary>
        private static int? TabIndex(Element e) => int.TryParse(e.GetAttribute(KnownAtoms.Tabindex), out int index) ? index : null;

        /// <summary>
        /// Focusable (HTML §6.6.3): links, buttons, form fields, frames and anything with a tabindex, when they are rendered and
        /// not disabled. Tab enters a frame's document rather than stopping at it; a press on its border focuses it (Chromium).
        /// </summary>
        private bool IsFocusable(Element e)
            => (e.IsLink || e.CanBeDisabled || TabIndex(e) != null || e.Tag == KnownAtoms.Iframe) && !e.IsDisabled && IsRendered(e);

        private bool IsRendered(Element e)
        {
            Layout.LayoutRect box = view.Layout.BoxOf(e);
            return box.Width > 0 || box.Height > 0;
        }

        private Element FocusableAncestor(Element element)
        {
            for (Element e = element; e != null; e = FlatTree.ParentElement(e))
            {
                if (IsFocusable(e))
                    return e;
            }
            return null;
        }

        /// <summary>
        /// The next (or previous) element in the sequential focus order after <paramref name="current"/> (from the start, or
        /// the end, without one): positive tabindex values first, in increasing order and then document order; then the
        /// rest in document order; a negative tabindex never. Past the last it wraps to none, then the first, as a document alone does.
        /// From an element outside the order (a negative tabindex), the nearest in the order after it, or before it, in tree order.
        /// </summary>
        private Element NextInOrder(Element current, bool backwards)
        {
            view.EnsureLayout();                // elements made since the last frame have their boxes, so they count as rendered
            var order = new List<(int Key, int Position, Element Element)>();
            int position = 0, currentPosition = -1;
            Collect(view.Document.DocumentElement);
            if (order.Count == 0)
                return null;
            order.Sort((a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Position.CompareTo(b.Position));
            int at = current == null ? -1 : order.FindIndex(o => o.Element == current);
            if (at >= 0)
            {
                int next = at + (backwards ? -1 : 1);
                return next >= 0 && next < order.Count ? order[next].Element : null;
            }
            if (currentPosition < 0)
                return order[backwards ? ^1 : 0].Element;
            Element nearest = null;
            int nearestPosition = backwards ? -1 : int.MaxValue;
            foreach ((_, int candidate, Element element) in order)
            {
                if (backwards ? candidate < currentPosition && candidate > nearestPosition : candidate > currentPosition && candidate < nearestPosition)
                    (nearest, nearestPosition) = (element, candidate);
            }
            return nearest;

            void Collect(Element e)
            {
                if (e == null)
                    return;
                int here = position++;
                if (e == current)
                    currentPosition = here;
                int? index = TabIndex(e);
                if (IsFocusable(e) && (index ?? 0) >= 0)
                    order.Add((index is > 0 ? index.Value : int.MaxValue, here, e));
                for (Element child = e.FirstElementChild; child != null; child = child.NextElementSibling)
                    Collect(child);
            }
        }

        /// <summary>
        /// The wheel turned by (<paramref name="notchesX"/>, <paramref name="notchesY"/>), positive right and down, with the
        /// pointer at (<paramref name="x"/>, <paramref name="y"/>): the innermost scroller under it that can still move that
        /// way scrolls, else the next one out.
        /// </summary>
        public void Wheel(int notchesX, int notchesY, int x, int y)
        {
            if (_pressedFrame != null)
            {
                if (MapInto(_pressedFrame, x, y, out int px, out int py))
                    _pressedFrame.Wheel(notchesX, notchesY, px, py);
                return;
            }
            Element target = Hover(x, y, out Interaction inner, out int fx, out int fy, frames: _pressed == null);
            if (inner != null)
                inner.Wheel(notchesX, notchesY, fx, fy);                // its scrollers first, then out through the frame
            else if (Dispatch(UiEventType.Wheel, target, x, y, deltaX: notchesX, deltaY: notchesY))
                ScrollChain(target, notchesX * Device(WheelStep), notchesY * Device(WheelStep));
        }

        /// <summary>
        /// A finger dragged the content by (<paramref name="dx"/>, <paramref name="dy"/>) device pixels, positive scrolling right and
        /// down, at (<paramref name="x"/>, <paramref name="y"/>): the scroller under it scrolls as the wheel's would, by exactly
        /// that much. No wheel event: a touch pans.
        /// </summary>
        public void Pan(int dx, int dy, int x, int y)
        {
            HitResult hit = HitTest(x, y);
            if (FrameAt(hit, x, y, out int fx, out int fy) is { } inner)
                inner.Pan(dx, dy, fx, fy);
            else
                ScrollChain(hit.Element, dx, dy);
        }

        /// <summary>
        /// Whether a touch at (<paramref name="x"/>, <paramref name="y"/>) moving <paramref name="horizontally"/> (else
        /// vertically) may pan (Pointer Events §9): <c>touch-action</c> of the element under it and its ancestors, up to the
        /// first scroller that can move that way, must all allow it. A drag that may not pan reaches the page as pointer events.
        /// </summary>
        public bool TouchPans(int x, int y, bool horizontally)
        {
            int forbidding = horizontally ? CssKeywords.PanY : CssKeywords.PanX;
            HitResult hit = HitTest(x, y);
            if (FrameAt(hit, x, y, out int fx, out int fy) is { } inner)
                return inner.TouchPans(fx, fy, horizontally);
            for (Element e = hit.Element ?? view.Document.DocumentElement; e != null; e = FlatTree.ParentElement(e))
            {
                int action = e.Style?.TouchAction.Keyword ?? CssKeywords.Auto;
                if (action == CssKeywords.None || action == forbidding)
                    return false;
                (int rangeX, int rangeY) = view.Scroll.Range(e);
                if (view.Scroll.IsScroller(e) && (horizontally ? rangeX : rangeY) > 0)
                    return true;
            }
            return true;
        }

        /// <summary>
        /// Scrolls the first scroller from <paramref name="from"/> outwards that can move by (dx, dy), then on from the frame
        /// showing this document, as Chromium chains out of a frame; false when none can.
        /// </summary>
        private bool ScrollChain(Element from, int dx, int dy)
        {
            ScrollState scroll = view.Scroll;
            for (Element e = from ?? view.Document.DocumentElement; e != null; e = FlatTree.ParentElement(e))
            {
                if (!scroll.IsScroller(e))
                    continue;
                (int ox, int oy) = scroll.Offset(e);
                if (scroll.ScrollTo(e, ox + dx, oy + dy))
                    return true;
            }
            return Parent is { } parent && parent.ScrollChain(_owner, dx, dy);
        }

        /// <summary>The scroller the keyboard scrolls: the focused element's, else the hovered one's, else the viewport's.</summary>
        private bool ScrollByKey(UiKey key, UiModifiers modifiers)
        {
            Element from = _focused ?? _hovered ?? view.Document.DocumentElement;
            Element scroller = from;
            while (scroller != null && !view.Scroll.IsScroller(scroller))
                scroller = FlatTree.ParentElement(scroller);
            if (scroller == null)
                return false;
            int step = Device(ArrowStep), page = Math.Max(step, ClientHeight(scroller) - step);
            (int maxX, int maxY) = view.Scroll.Range(scroller);
            (int dx, int dy) = key switch
            {
                UiKey.ArrowDown => (0, step),
                UiKey.ArrowUp => (0, -step),
                UiKey.ArrowRight => (step, 0),
                UiKey.ArrowLeft => (-step, 0),
                UiKey.PageDown => (0, page),
                UiKey.PageUp => (0, -page),
                UiKey.Space => (0, (modifiers & UiModifiers.Shift) != 0 ? -page : page),
                UiKey.Home => (0, -maxY),
                UiKey.End => (0, maxY),
                _ => (0, 0),
            };
            return (dx != 0 || dy != 0) && ScrollChain(scroller, dx, dy);
        }

        private int ClientWidth(Element scroller)
        {
            Layout.LayoutBox box = view.Layout.BoxFor(scroller);
            if (box == null)
                return 0;
            int units = box == view.Layout.Root ? view.Layout.ViewportWidth : box.Width - box.BorderLeft - box.BorderRight;
            return units / Layout.LayoutUnits.PerPixel;
        }

        /// <summary>The height of what a scroller shows, in device pixels: the viewport's for the root, else its padding box's.</summary>
        private int ClientHeight(Element scroller)
        {
            Layout.LayoutBox box = view.Layout.BoxFor(scroller);
            if (box == null)
                return 0;
            int units = box == view.Layout.Root ? view.Layout.ViewportHeight : box.Height - box.BorderTop - box.BorderBottom;
            return units / Layout.LayoutUnits.PerPixel;
        }

        /// <summary>
        /// Scrolls every scroller around <paramref name="element"/>, innermost first, so it shows: its top at the top of
        /// each (<paramref name="start"/>, as a fragment does), or by the least that brings it into view (focus).
        /// </summary>
        public void ScrollIntoView(Element element, bool start)
        {
            Reveal(element, start);
            if (element.IsConnected)
                Called?.Invoke(UiCall.ScrollIntoView, element, start);
        }

        private void Reveal(Element element, bool start)
        {
            Layout.LayoutRect box = view.Layout.BoxOf(element);
            int x = box.X / Layout.LayoutUnits.PerPixel, y = box.Y / Layout.LayoutUnits.PerPixel;
            int width = box.Width / Layout.LayoutUnits.PerPixel, height = box.Height / Layout.LayoutUnits.PerPixel;
            for (Element a = FlatTree.ParentElement(element); a != null; a = FlatTree.ParentElement(a))
            {
                if (!view.Scroll.IsScroller(a))
                    continue;
                Layout.LayoutBox scrollerBox = view.Layout.BoxFor(a);
                bool viewport = scrollerBox == view.Layout.Root;
                Layout.LayoutRect outer = view.Layout.BoxOf(a);
                int left = viewport ? 0 : (outer.X + scrollerBox.BorderLeft) / Layout.LayoutUnits.PerPixel;
                int top = viewport ? 0 : (outer.Y + scrollerBox.BorderTop) / Layout.LayoutUnits.PerPixel;
                int clientWidth = ClientWidth(a), clientHeight = ClientHeight(a);
                (int ox, int oy) = view.Scroll.Offset(a);
                int nx = Align(x - left, width, ox, clientWidth), ny = Align(y - top, height, oy, clientHeight);
                view.Scroll.ScrollTo(a, nx, ny);
                (int fx, int fy) = view.Scroll.Offset(a);
                x -= fx;                                            // where it now shows, for the scrollers further out
                y -= fy;
            }

            int Align(int position, int size, int offset, int client)
                => start ? position : position < offset ? position : position + size > offset + client ? position + size - client : offset;
        }

        /// <summary>
        /// HTML's focusing fix-up (§6.6.4): an element the document no longer holds (a handler removed it) is neither focused
        /// nor hovered nor pressed; focus falls back to none, and Tab starts again from the start.
        /// </summary>
        private void ForgetRemoved()
        {
            if (_focused != null && !_focused.IsConnected)
                ForgetRemovedFocus();
            if (_hovered != null && !_hovered.IsConnected)
                _hovered = ConnectedChainStart(ElementState.Hover);
            if (_active != null && !_active.IsConnected)
                _active = ConnectedChainStart(ElementState.Active);
            if (_pressed != null && !_pressed.IsConnected)
                _pressed = null;
            if (_openSelect != null && !_openSelect.Element.IsConnected)
                CloseSelect();
            if (_capture != null && !_capture.IsConnected || _pendingCapture != null && !_pendingCapture.IsConnected)
                _capture = _pendingCapture = null;                      // no lostpointercapture: the engine has no document target
            if (_pointerFrame != null && Gone(_pointerFrame))
                _pointerFrame = null;
            if (_pressedFrame != null && Gone(_pressedFrame))
                _pressedFrame = null;
            view.Selection.ForgetRemoved();
        }

        /// <summary>A frame's interaction this one routes to is no longer its frame's: the frame was removed or shows another source.</summary>
        private bool Gone(Interaction inner) => !inner._owner.IsConnected || view.Frames.InteractionOf(inner._owner) != inner;

        /// <summary>
        /// The deepest connected element with <paramref name="state"/>: a removed chain start's nearest former ancestor still
        /// in the document, which the chain continues from, as Chromium's boundary events do. The removed elements lose the
        /// state unannounced; an insertion restyles them anyway.
        /// </summary>
        private Element ConnectedChainStart(ElementState state)
        {
            List<Element> listed = view.Document.InTransientState;
            Element deepest = null;
            int deepestDepth = -1;
            for (int i = listed.Count - 1; i >= 0; i--)                 // backwards: clearing the last state unlists the element
            {
                Element e = listed[i];
                if ((e.State & state) == 0)
                    continue;
                if (!e.IsConnected)
                    e.SetState(state, false);
                else if (Depth(e) is var depth && depth > deepestDepth)
                    (deepest, deepestDepth) = (e, depth);
            }
            return deepest;
        }

        /// <summary>
        /// The focused element was removed: the focus goes to none, and <c>:focus-within</c> leaves its former ancestors.
        /// HTML's removing steps fire no <c>blur</c> or <c>change</c>.
        /// </summary>
        private void ForgetRemovedFocus()
        {
            if (_focusFrame != null)
            {
                _focusFrame.ForgetFocus();
                _focusFrame = null;
            }
            _focused.SetState(ElementState.Focus | ElementState.FocusVisible, false);   // unannounced: an insertion restyles it
            _focused = null;
            _focusWithin = ConnectedChainStart(ElementState.FocusWithin);
            SetChain(ref _focusWithin, null, ElementState.FocusWithin);
        }

        /// <summary>The frame showing this document went while it held the focus: its focused element loses it unannounced.</summary>
        private void ForgetFocus()
        {
            if (_focusFrame != null)
            {
                _focusFrame.ForgetFocus();
                _focusFrame = null;
            }
            if (_focused == null)
                return;
            _focused.SetState(ElementState.Focus | ElementState.FocusVisible, false);
            _focused = null;
            SetChain(ref _focusWithin, null, ElementState.FocusWithin);
        }


        /// <summary>
        /// The system took the pointer (a touch that became a scroll): what it pressed is released without a click, and a
        /// scrollbar drag or text selection it began ends where it is (Pointer Events §4.1.3.4, pointercancel).
        /// </summary>
        public void PointerCancel()
        {
            ForgetRemoved();
            Element captured = _capture;
            (_capture, _pendingCapture, _buttons) = (null, null, 0);
            Dispatch(UiEventType.LostPointerCapture, captured);
            _pressedFrame?.PointerCancel();
            _pressedFrame = null;
            _drag = null;
            (_selecting, _selectingText) = (null, false);
            SetChain(ref _active, null, ElementState.Active);
            _pressed = null;
        }

        /// <summary>The pointer left the screen (or the document lost it): nothing is hovered or pressed any more; the hovered element gets pointerout, its chain pointerleave.</summary>
        public void PointerLeave() => LeaveAt(0, 0);

        /// <summary><see cref="PointerLeave"/> at (<paramref name="x"/>, <paramref name="y"/>): a frame's document's chain first, then this one's, as Chromium orders them.</summary>
        private void LeaveAt(int x, int y)
        {
            ForgetRemoved();
            if (_pointerFrame != null)
                LeaveFrame(x, y);
            _pressedFrame = null;
            Dispatch(UiEventType.PointerOut, _hovered, x, y);
            SetChain(ref _hovered, null, ElementState.Hover, x, y);
            SetChain(ref _active, null, ElementState.Active);
            _pressed = null;
            _overText = false;
        }

        /// <summary>The pointer left the frame it was over: that document's hover chain goes, at the point in its viewport.</summary>
        private void LeaveFrame(int x, int y)
        {
            Interaction inner = _pointerFrame;
            _pointerFrame = null;
            MapInto(inner, x, y, out int fx, out int fy);
            inner.LeaveAt(fx, fy);
        }

        private Element Hover(int x, int y) => Hover(x, y, out _, out _, out _, frames: false);

        /// <summary>
        /// The element at the point (the root where nothing is: the canvas belongs to it), made the hover chain's start. With
        /// <paramref name="frames"/>, a point in a shown frame's content box also gives that frame's interaction
        /// (<paramref name="inner"/>) and the point in its viewport, for the caller to pass the event on to; the frame element
        /// is hovered here. A frame the pointer was over before has its document's chain left first (Chromium's order).
        /// </summary>
        private Element Hover(int x, int y, out Interaction inner, out int fx, out int fy, bool frames = true)
        {
            ForgetRemoved();                                            // no leave events at elements a handler removed
            HitResult hit = HitTest(x, y);
            (fx, fy) = (0, 0);
            inner = frames ? FrameAt(hit, x, y, out fx, out fy) : null;
            if (_pointerFrame != null && _pointerFrame != inner)
                LeaveFrame(x, y);
            if (frames)
                _pointerFrame = inner;
            _overText = hit.OverText;
            Element target = hit.Element ?? view.Document.DocumentElement;
            MoveHover(target, x, y);
            return target;
        }

        /// <summary>Moves the hover chain to <paramref name="target"/>: pointerout, pointerleave up the old chain, pointerover, pointerenter down the new one (Pointer Events §4.1.3).</summary>
        private void MoveHover(Element target, int x, int y)
        {
            Element previous = _hovered;
            if (previous == target)
                return;
            Dispatch(UiEventType.PointerOut, previous, x, y);
            SetChain(ref _hovered, target, ElementState.Hover, x, y);
            Dispatch(UiEventType.PointerOver, target, x, y);
            for (int i = _entered.Count - 1; i >= 0; i--)
                Dispatch(UiEventType.PointerEnter, _entered[i], x, y);
            _entered.Clear();
        }

        /// <summary>
        /// The display list's hit at the point; for a frame's document, nothing outside its viewport (a pointer a press inside
        /// holds reaches its root there, as in Chromium).
        /// </summary>
        private HitResult HitTest(int x, int y)
            => _owner != null && (x < 0 || y < 0 || x >= view.List.Width || y >= view.List.Height) ? default : view.List.HitTest(x, y);

        /// <summary>The interaction of the shown frame whose content box <paramref name="hit"/> is in, with the point in its viewport; null elsewhere.</summary>
        private Interaction FrameAt(HitResult hit, int x, int y, out int fx, out int fy)
        {
            (fx, fy) = (0, 0);
            if (hit.Element is not { IsConnected: true } frame || frame.Tag != KnownAtoms.Iframe || hit.Part != HitPart.Box
                || view.Frames.InteractionOf(frame) is not { } inner || !FramePoint(frame, x, y, out fx, out fy, out PixelRect content)
                || fx < 0 || fy < 0 || fx >= content.Width || fy >= content.Height)
                return null;
            inner.FollowParent();
            return inner;
        }

        /// <summary>The point in <paramref name="inner"/>'s viewport, wherever it is; false when its frame is not painted now.</summary>
        private bool MapInto(Interaction inner, int x, int y, out int fx, out int fy)
        {
            inner.FollowParent();
            return FramePoint(inner._owner, x, y, out fx, out fy, out _);
        }

        /// <summary>
        /// The device px of <paramref name="frame"/>'s viewport holding the point: through the inverse of the transform the
        /// frame was painted under, less its content box's origin. False when the frame was not painted.
        /// </summary>
        private bool FramePoint(Element frame, int x, int y, out int fx, out int fy, out PixelRect content)
        {
            DisplayList list = view.List;
            foreach (DisplayFrame painted in list.Frames)
            {
                if (painted.Element != frame)
                    continue;
                float px = x + 0.5f, py = y + 0.5f;
                if (painted.Transform >= 0)
                    (px, py) = list.Transforms[painted.Transform].Matrix.Inverse().Apply(px, py);
                content = painted.Content;
                (fx, fy) = ((int)MathF.Floor(px - content.X), (int)MathF.Floor(py - content.Y));
                return true;
            }
            (fx, fy, content) = (0, 0, default);
            return false;
        }

        /// <summary>A frame's document follows its host's pointer kind and clock.</summary>
        private void FollowParent()
        {
            if (Parent is { } parent)
                (Touch, Clock) = (parent.Touch, parent.Clock);
        }

        // ---- pointer capture (Pointer Events §10; Embedding-Requirements.md ER30) ----

        /// <summary>
        /// Gives the pointer to <paramref name="element"/>, an element of this document, while a button is down: from the next
        /// pointer event on (after its <see cref="UiEventType.GotPointerCapture"/>), moves and the release go to it wherever
        /// the pointer is, outside its box and its frame too, and it stays hovered; the last button's release (after its
        /// pointerup) or a cancel ends it with <see cref="UiEventType.LostPointerCapture"/>. False, changing nothing, without
        /// a button down or for an element that is removed or another document's.
        /// </summary>
        /// <remarks>For a host's services (dragging a tab, resizing a pane) and the engine's own drags, as the DOM's <c>setPointerCapture</c>.</remarks>
        public bool SetPointerCapture(Element element)
        {
            if (_buttons == 0 || element == null || !element.IsConnected || element.Document != view.Document)
                return false;
            _pendingCapture = element;
            return true;
        }

        /// <summary>Gives the pointer back from <paramref name="element"/> at the next pointer event, as the DOM's <c>releasePointerCapture</c>.</summary>
        public void ReleasePointerCapture(Element element)
        {
            if (element != null && element == _pendingCapture)
                _pendingCapture = null;
        }

        /// <summary>Whether <paramref name="element"/> holds the pointer, or will at the next pointer event (the DOM's <c>hasPointerCapture</c>).</summary>
        public bool HasPointerCapture(Element element) => element != null && element == _pendingCapture;

        /// <summary>A capture asked for or released since the last pointer event takes effect: lostpointercapture, then gotpointercapture.</summary>
        private void ApplyCapture(int x, int y)
        {
            if (_pendingCapture == _capture)
                return;
            Element old = _capture;
            _capture = _pendingCapture;
            Dispatch(UiEventType.LostPointerCapture, old, x, y);
            Dispatch(UiEventType.GotPointerCapture, _capture, x, y);
        }

        /// <summary>
        /// A release while an element holds the pointer: pointerup to it; lostpointercapture once no button is down; the click
        /// where it went down and the capturing element meet; then the hover follows the pointer, in this document only
        /// (Chromium leaves a frame under it until the next move).
        /// </summary>
        private void CapturedUp(int button, int x, int y, bool click)
        {
            Element captured = _capture;
            Dispatch(UiEventType.PointerUp, captured, x, y, button);
            if (_buttons == 0)
            {
                (_capture, _pendingCapture) = (null, null);
                Dispatch(UiEventType.LostPointerCapture, captured, x, y);
            }
            if (button != PrimaryButton)
                return;
            (_selecting, _selectingText) = (null, false);
            SetChain(ref _active, null, ElementState.Active);
            Element clicked = _pressed != null && captured.IsConnected ? CommonAncestor(_pressed, captured) : null;
            _pressed = null;
            if (clicked != null && click)
                Click(clicked, x, y);
            if (_capture == null)
                Hover(x, y);
        }

        // The elements the hover chain just gained, innermost first, for pointerenter (outermost first).
        private readonly List<Element> _entered = new List<Element>();

        /// <summary>Moves a chain's start from <paramref name="current"/> to <paramref name="next"/>: the state leaves the elements only the old chain has and reaches those only the new one has.</summary>
        private void SetChain(ref Element current, Element next, ElementState state, int x = 0, int y = 0)
        {
            if (current == next)
                return;
            Element common = current != null && next != null ? CommonAncestor(current, next) : null;
            for (Element e = current; e != null && e != common; e = FlatTree.ParentElement(e))
            {
                if (e.SetState(state, false))
                    Changed(e, state);
                if (state == ElementState.Hover)
                    Dispatch(UiEventType.PointerLeave, e, x, y);
            }
            for (Element e = next; e != null && e != common; e = FlatTree.ParentElement(e))
            {
                if (e.SetState(state, true))
                    Changed(e, state);
                if (state == ElementState.Hover)
                    _entered.Add(e);
            }
            current = next;
        }

        /// <summary>A state changed: restyle what selectors say; a scroller's hover also shows or hides its scrollbars.</summary>
        private void Changed(Element element, ElementState state)
        {
            style.StateChanged(element, state);
            if (state == ElementState.Hover && view.Scroll.IsScroller(element) && view.Scroll.Range(element) != default)
                element.MarkDirty(NodeFlags.PaintDirty);
        }

        private static Element CommonAncestor(Element a, Element b)
        {
            int depthA = Depth(a), depthB = Depth(b);
            for (; depthA > depthB; depthA--)
                a = (Element)a.Parent;
            for (; depthB > depthA; depthB--)
                b = (Element)b.Parent;
            while (a != b)
            {
                a = FlatTree.ParentElement(a);
                b = FlatTree.ParentElement(b);
            }
            return a;
        }

        private static int Depth(Element element)
        {
            int depth = 0;
            for (Element parent = FlatTree.ParentElement(element); parent != null; parent = FlatTree.ParentElement(parent))
                depth++;
            return depth;
        }

        // One event object per dispatch depth: a listener may cause a dispatch (focusing in a click handler) before its own ends.
        private readonly List<UiEventArgs> _events = new List<UiEventArgs>();
        private readonly List<List<Element>> _paths = new List<List<Element>>();
        private int _depth;

        /// <summary>
        /// Dispatches an event to the listeners along the target's path (DOM §2.9): capturing from the root down to the
        /// target's parent, at the target, then bubbling back up, until one stops it. Reports it through
        /// <see cref="Dispatched"/>. Returns whether the engine's default action should follow (no listener prevented it).
        /// The point, in device px, reaches the page in CSS px: the one place input is divided by the ratio.
        /// </summary>
        private bool Dispatch(UiEventType type, Element target, int x = 0, int y = 0, int button = -1,
            UiKey key = UiKey.Other, UiModifiers modifiers = UiModifiers.None, int text = 0, int deltaX = 0, int deltaY = 0)
        {
            if (target == null)
                return true;
            double scale = view.DeviceScale, cssX = x / scale, cssY = y / scale;
            Report(new UiEvent(type, target, cssX, cssY, button));
            IDocumentEventHost host = view.Document.EventHost;
            if (view.Document.ListenerCount == 0 && host == null)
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
                (e.X, e.Y, e.Button, e.Key, e.Modifiers, e.Text, e.DeltaX, e.DeltaY) = (cssX, cssY, button, key, modifiers, text, deltaX, deltaY);
                e.Touch = Touch;
                host?.Dispatch(e);
                if (view.Document.ListenerCount == 0 || e.PropagationStopped)
                    return !e.DefaultPrevented;
                path.Clear();
                for (Element element = target; element != null; element = FlatTree.ParentElement(element))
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

        private void Report(UiEvent e)
        {
            Dispatched?.Invoke(e);
            Parent?.Report(e);
        }

        /// <summary>The element's listeners for the event in this phase (at the target, capturing ones first, then the rest).</summary>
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
