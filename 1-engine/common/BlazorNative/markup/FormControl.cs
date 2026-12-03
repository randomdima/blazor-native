using System;
using System.Collections;
using System.Collections.Generic;
namespace BlazorNative.Dom
{
    /// <summary>What a form control is (Interaction-Plan.md §3.4, U3.4).</summary>
    public enum ControlKind : byte
    {
        None,

        /// <summary>
        /// A single-line text field: <c>input</c> of type text (the default), search, email, url, tel, password or number;
        /// a password field is <see cref="FormControl.Masked"/>.
        /// </summary>
        TextField,
        TextArea,
        Checkbox,
        Radio,

        /// <summary><c>input</c> of type button, submit or reset: its value is its label.</summary>
        InputButton,

        /// <summary><c>input type=hidden</c>: no box, nothing to do.</summary>
        Hidden,

        /// <summary>A drop-down <c>select</c> (one choice; <c>multiple</c> and <c>size</c> are not read): it shows its chosen option and opens a list of them.</summary>
        Select,
    }

    /// <summary>
    /// A form control's own state, apart from its attributes (HTML §4.10): the value it holds and whether it is checked.
    /// They are read from the <c>value</c> (or a text area's text) and <c>checked</c> attributes when the control is made,
    /// then change only through the person and <see cref="Value"/> and <see cref="Checked"/>: later changes of those
    /// attributes are not read (HTML's dirty flags are not kept; Razor's renderer sets both properties). The behaviour
    /// object of U1.9's registry idea, kept on the element.
    /// </summary>
    public sealed class FormControl
    {
        private string _value;

        private FormControl(Element element, ControlKind kind, FormControl previous)
        {
            Element = element;
            Kind = kind;
            Masked = kind == ControlKind.TextField && TypeIs(element, "password");
            if (previous is { IsText: true } && IsText)
                Anchor = Focus = (_value = previous._value).Length;     // HTML keeps the value across text types (§4.10.5, type change)
            else
                _value = kind == ControlKind.TextArea ? TextOf(element) : kind == ControlKind.Select ? "" : element.GetAttribute(KnownAtoms.Value) ?? (IsCheckable ? "on" : "");
            bool check = IsCheckable && (previous is { IsCheckable: true } ? previous.Checked : element.GetAttribute(KnownAtoms.Checked) != null);
            if (element.SetState(ElementState.Checked, check) && element.Style != null)
            {
                element.Document.StateChanged(element, ElementState.Checked);
                element.MarkDirty(NodeFlags.PaintDirty);
            }
        }

        public Element Element { get; }
        public ControlKind Kind { get; }

        /// <summary>A password field: shown as a bullet per code point, never copied or cut, its words not told apart.</summary>
        public bool Masked { get; }

        private bool IsCheckable => Kind is ControlKind.Checkbox or ControlKind.Radio;

        /// <summary>A text control's text; a select's chosen option's value (setting it chooses the option with that value).</summary>
        public string Value
        {
            get => Kind == ControlKind.Select ? ValueOf(SelectedOption) : _value;
            set
            {
                if (Kind == ControlKind.Select)
                {
                    ChooseValue(value ?? "");
                    return;
                }
                _value = value ?? "";
                Anchor = Focus = _value.Length;
                Element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                if (Element.FeedId != 0)
                    Element.Document.Feed.ValueSet(Element, _value);
            }
        }

        /// <summary>A checkbox's or radio button's checkedness. Setting it fires no event, as in HTML; checking a radio button unchecks the others of its name.</summary>
        public bool Checked
        {
            get => (Element.State & ElementState.Checked) != 0;
            set
            {
                if (Checked == value)
                    return;
                SetChecked(Element, value);
                if (value && Kind == ControlKind.Radio && Element.GetAttribute(KnownAtoms.Name) is { Length: > 0 } name && Element.Document.DocumentElement is { } root)
                    UncheckGroup(root, Element, name);
            }
        }

        private static void UncheckGroup(Element e, Element keep, string group)
        {
            if (e != keep && Of(e) is { Kind: ControlKind.Radio, Checked: true } other && e.GetAttribute(KnownAtoms.Name) == group)
                SetChecked(other.Element, false);
            for (Element child = e.FirstElementChild; child != null; child = child.NextElementSibling)
                UncheckGroup(child, keep, group);
        }

        private static void SetChecked(Element element, bool on)
        {
            if (!element.SetState(ElementState.Checked, on))
                return;
            element.Document.StateChanged(element, ElementState.Checked);
            element.MarkDirty(NodeFlags.PaintDirty);                 // its mark, whatever the selectors say
            if (element.FeedId != 0)
                element.Document.Feed.CheckedSet(element, on);
        }

        // ---- editing (Interaction-Plan.md §4.7, U3.5): a selection from an anchor to a focus, in UTF-16 positions ----

        /// <summary>Where a selection started; the caret is at <see cref="Focus"/>, and they are equal when nothing is selected.</summary>
        public int Anchor { get; private set; }
        public int Focus { get; private set; }

        public int SelectionStart => System.Math.Min(Anchor, Focus);
        public int SelectionEnd => System.Math.Max(Anchor, Focus);
        public bool HasSelection => Anchor != Focus;
        public string SelectedText => _value[SelectionStart..SelectionEnd];

        /// <summary>Whether the blinking caret is drawn now (Interaction's timer turns it on and off).</summary>
        public bool CaretVisible { get; internal set; } = true;

        /// <summary>A field's text moved left by this many pixels so the caret shows; the painter keeps it so when <see cref="RevealCaret"/>.</summary>
        public int ScrollX { get; internal set; }

        /// <summary>The painter should move the text so the caret shows (after an edit or a caret move).</summary>
        public bool RevealCaret { get; internal set; }

        /// <summary>Puts the caret at <paramref name="position"/>, or moves the selection's focus there with <paramref name="extend"/>.</summary>
        public void Select(int position, bool extend = false)
        {
            Focus = System.Math.Clamp(SnapToCharacter(position), 0, _value.Length);
            if (!extend)
                Anchor = Focus;
            Changed();
        }

        public void SelectRange(int anchor, int focus)
        {
            Anchor = System.Math.Clamp(SnapToCharacter(anchor), 0, _value.Length);
            Focus = System.Math.Clamp(SnapToCharacter(focus), 0, _value.Length);
            Changed();
        }

        /// <summary>Replaces the selection with <paramref name="text"/> (a field drops line breaks), the caret after it.</summary>
        public void Insert(string text)
        {
            if (Kind == ControlKind.TextField)
                text = text.Replace("\r", "").Replace("\n", "");
            int start = SelectionStart;
            _value = string.Concat(_value.AsSpan(0, start), text, _value.AsSpan(SelectionEnd));
            Anchor = Focus = start + text.Length;
            Element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            if (Element.FeedId != 0)
                Element.Document.Feed.ValueSet(Element, _value);
            Changed();
        }

        /// <summary>Deletes the selection, or the character before (<paramref name="forward"/> false) or after the caret; false when there was nothing.</summary>
        public bool Delete(bool forward, bool word = false)
        {
            if (!HasSelection)
            {
                int to = forward ? (word ? NextWord(Focus) : NextCharacter(Focus)) : (word ? PreviousWord(Focus) : PreviousCharacter(Focus));
                if (to == Focus)
                    return false;
                Anchor = to;
            }
            Insert("");
            return true;
        }

        /// <summary>The position one character (a surrogate pair counted as one) after or before <paramref name="position"/>.</summary>
        public int NextCharacter(int position) => position >= _value.Length ? _value.Length
            : position + (char.IsHighSurrogate(_value[position]) && position + 1 < _value.Length ? 2 : 1);

        public int PreviousCharacter(int position) => position <= 0 ? 0
            : position - (position >= 2 && char.IsLowSurrogate(_value[position - 1]) && char.IsHighSurrogate(_value[position - 2]) ? 2 : 1);

        /// <summary>
        /// The end of the next word: past spaces and punctuation, then past letters and digits. Word boundaries are this simple
        /// rule, not UAX 29 (Interaction-Plan.md §8). A masked field is one word.
        /// </summary>
        public int NextWord(int position)
        {
            if (Masked)
                return _value.Length;
            while (position < _value.Length && !IsWordCharacter(_value[position]))
                position++;
            while (position < _value.Length && IsWordCharacter(_value[position]))
                position++;
            return position;
        }

        public int PreviousWord(int position)
        {
            if (Masked)
                return 0;
            while (position > 0 && !IsWordCharacter(_value[position - 1]))
                position--;
            while (position > 0 && IsWordCharacter(_value[position - 1]))
                position--;
            return position;
        }

        /// <summary>The word around <paramref name="position"/> (for a double click): its start and end, or the run of other characters there; all of a masked field.</summary>
        public (int Start, int End) WordAt(int position)
        {
            if (Masked)
                return (0, _value.Length);
            position = System.Math.Clamp(position, 0, _value.Length);
            bool word = position < _value.Length ? IsWordCharacter(_value[position]) : position > 0 && IsWordCharacter(_value[position - 1]);
            int start = position, end = position;
            while (start > 0 && IsWordCharacter(_value[start - 1]) == word)
                start--;
            while (end < _value.Length && IsWordCharacter(_value[end]) == word)
                end++;
            return (start, end);
        }

        /// <summary>The start and end of the line <paramref name="position"/> is on: the whole value in a field, between line breaks in a text area.</summary>
        public (int Start, int End) LineAt(int position)
        {
            if (Kind != ControlKind.TextArea)
                return (0, _value.Length);
            int start = position > 0 ? _value.LastIndexOf('\n', position - 1) + 1 : 0;
            int end = _value.IndexOf('\n', position);
            return (start, end < 0 ? _value.Length : end);
        }

        private static bool IsWordCharacter(char c) => char.IsLetterOrDigit(c) || c == '_' || char.IsSurrogate(c);

        private int SnapToCharacter(int position)
            => position > 0 && position < _value.Length && char.IsLowSurrogate(_value[position]) && char.IsHighSurrogate(_value[position - 1]) ? position - 1 : position;

        /// <summary>The selection or caret moved: show the caret at once, keep it in view, repaint.</summary>
        private void Changed()
        {
            CaretVisible = true;
            RevealCaret = true;
            Element.MarkDirty(NodeFlags.PaintDirty);
            if (Element.FeedId != 0)
                Element.Document.Feed.SelectionSet(Element, Anchor, Focus);
        }

        public bool IsText => Kind is ControlKind.TextField or ControlKind.TextArea;

        // ---- what a text control shows: its value, or a masked field's bullets, whose positions are code points ----

        private const char Bullet = '•';
        private string _masked, _maskedValue;

        /// <summary>The text a text control lays out: its value, or a bullet per code point of a masked field's (made once per value).</summary>
        public string ShownText
        {
            get
            {
                if (!Masked)
                    return _value;
                if (!ReferenceEquals(_maskedValue, _value))
                    (_masked, _maskedValue) = (new string(Bullet, ToShown(_value.Length)), _value);
                return _masked;
            }
        }

        /// <summary>A position in <see cref="Value"/> as one in <see cref="ShownText"/>.</summary>
        public int ToShown(int position)
        {
            if (!Masked)
                return position;
            int shown = 0;
            for (int at = 0; at < position; at = NextCharacter(at))
                shown++;
            return shown;
        }

        /// <summary>A position in <see cref="ShownText"/> as one in <see cref="Value"/>.</summary>
        public int FromShown(int shown)
        {
            if (!Masked)
                return shown;
            int position = 0;
            for (int i = 0; i < shown && position < _value.Length; i++)
                position = NextCharacter(position);
            return position;
        }

        // ---- a select's options (HTML §4.10.7) ----

        private Element _chosen, _highlight;
        private string _requested;

        /// <summary>What <see cref="SelectedOption"/> starts from: the value asked for (<see cref="Value"/>), else the option chosen; both null to derive it from the options.</summary>
        internal (string Requested, Element Chosen) Choice => (_requested, _chosen);

        /// <summary>The select's options in tree order: its option children and those of its optgroup children, walked as enumerated.</summary>
        public OptionList Options() => new OptionList(this);

        /// <summary>The option after <paramref name="option"/> in tree order (the first after null); null past the last.</summary>
        public Element NextOption(Element option)
        {
            if (option == null)
                return FirstFrom(Element.FirstElementChild);
            if (option.Parent != Element)
            {
                for (Element o = option.NextElementSibling; o != null; o = o.NextElementSibling)
                {
                    if (o.Tag == KnownAtoms.Option)
                        return o;
                }
                return FirstFrom(((Element)option.Parent).NextElementSibling);
            }
            return FirstFrom(option.NextElementSibling);

            static Element FirstFrom(Element child)
            {
                for (; child != null; child = child.NextElementSibling)
                {
                    if (child.Tag == KnownAtoms.Option)
                        return child;
                    if (child.Tag != KnownAtoms.Optgroup)
                        continue;
                    for (Element o = child.FirstElementChild; o != null; o = o.NextElementSibling)
                    {
                        if (o.Tag == KnownAtoms.Option)
                            return o;
                    }
                }
                return null;
            }
        }

        /// <summary>The option before <paramref name="option"/> in tree order (the last before null); null before the first.</summary>
        public Element PreviousOption(Element option)
        {
            if (option == null)
                return LastFrom(LastElementChild(Element));
            if (option.Parent != Element)
            {
                for (Element o = option.PreviousElementSibling; o != null; o = o.PreviousElementSibling)
                {
                    if (o.Tag == KnownAtoms.Option)
                        return o;
                }
                return LastFrom(((Element)option.Parent).PreviousElementSibling);
            }
            return LastFrom(option.PreviousElementSibling);

            static Element LastFrom(Element child)
            {
                for (; child != null; child = child.PreviousElementSibling)
                {
                    if (child.Tag == KnownAtoms.Option)
                        return child;
                    if (child.Tag != KnownAtoms.Optgroup)
                        continue;
                    for (Element o = LastElementChild(child); o != null; o = o.PreviousElementSibling)
                    {
                        if (o.Tag == KnownAtoms.Option)
                            return o;
                    }
                }
                return null;
            }

            static Element LastElementChild(Element parent) => parent.LastChild as Element ?? parent.LastChild?.PreviousElementSibling;
        }

        /// <summary>Whether <paramref name="option"/> is one of the select's options now.</summary>
        public bool HasOption(Element option)
            => option != null && option.Tag == KnownAtoms.Option
               && (option.Parent == Element || (option.Parent is Element group && group.Tag == KnownAtoms.Optgroup && group.Parent == Element));

        /// <summary>
        /// The option a select shows: the one chosen (by the person, or by <see cref="Value"/>, which may name an option
        /// added later, as Razor sets a select's value before its options), else the last with a <c>selected</c> attribute,
        /// else the first that is not disabled; null when there is none.
        /// </summary>
        /// <remarks>
        /// A value asked for before an option has it is resolved by the first read that finds one, to the first such option
        /// in tree order, which is then chosen as the person chooses (and reported so: Tech-Debt S94). A document with a
        /// <see cref="MutationFeed"/> is also read at each take, so its mirror resolves at the take, not at its own reads.
        /// </remarks>
        public Element SelectedOption
        {
            get
            {
                if (HasOption(_chosen))
                    return _chosen;
                if (_requested != null)
                {
                    foreach (Element option in Options())
                    {
                        if (ValueOf(option) != _requested)
                            continue;
                        (_chosen, _requested) = (option, null);
                        if (Element.FeedId != 0)
                            Element.Document.Feed.OptionChosen(Element, option);
                        return option;
                    }
                    return null;
                }
                Element selected = null, enabled = null;
                foreach (Element option in Options())
                {
                    if (option.GetAttribute(KnownAtoms.Selected) != null)
                        selected = option;
                    if (enabled == null && !OptionDisabled(option))
                        enabled = option;
                }
                return selected ?? enabled;
            }
        }

        /// <summary>The index of <see cref="SelectedOption"/> among <see cref="Options"/>; -1 without one.</summary>
        public int SelectedIndex
        {
            get
            {
                Element selected = SelectedOption;
                int index = 0;
                foreach (Element option in Options())
                {
                    if (option == selected)
                        return index;
                    index++;
                }
                return -1;
            }
        }

        /// <summary>Chooses <paramref name="option"/> (one of the select's) as the person does: no event here, the caller dispatches.</summary>
        public void Choose(Element option)
        {
            (_chosen, _requested) = (option, null);
            Element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            if (Element.FeedId != 0)
                Element.Document.Feed.OptionChosen(Element, option);
        }

        private void ChooseValue(string value)
        {
            _chosen = null;
            _requested = value;
            Element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
            if (Element.FeedId != 0)
                Element.Document.Feed.SelectValueSet(Element, value);
        }

        /// <summary>An option's value: its <c>value</c> attribute, else its label.</summary>
        public static string ValueOf(Element option)
            => option == null ? "" : option.GetAttribute(KnownAtoms.Value) ?? LabelOf(option);

        // Labels whose text needed collapsing, by option: kept while the text still collapses to them.
        private Dictionary<Element, string> _labels;

        /// <summary>An option's text with its white space collapsed and trimmed, as a select shows it.</summary>
        /// <remarks>
        /// Allocates only when the text changed since last asked: a lone text child already collapsed is the label, and
        /// a label made for any other text is kept by the option's select and checked against the text, not rebuilt.
        /// </remarks>
        public static string LabelOf(Element option)
        {
            if (option == null)
                return "";
            if (option.FirstChild is TextNode only && only.NextSibling == null && IsCollapsed(only.Data))
                return only.Data;
            FormControl select = SelectOf(option);
            if (select?._labels != null && select._labels.TryGetValue(option, out string kept) && CollapsesTo(option, kept))
                return kept;
            string label = string.Join(' ', option.TextContent.Split(Element.Spaces, StringSplitOptions.RemoveEmptyEntries));
            if (select != null)
            {
                select._labels ??= new Dictionary<Element, string>();
                if (select._labels.Count > 16 && !select._labels.ContainsKey(option))
                    select.ForgetLabelsOfRemovedOptions();
                select._labels[option] = label;
            }
            return label;
        }

        private void ForgetLabelsOfRemovedOptions()
        {
            List<Element> removed = null;
            foreach (Element option in _labels.Keys)
            {
                if (!HasOption(option))
                    (removed ??= new List<Element>()).Add(option);
            }
            if (removed != null)
            {
                foreach (Element option in removed)
                    _labels.Remove(option);
            }
        }

        private static FormControl SelectOf(Element option)
        {
            Element parent = option.Parent as Element;
            if (parent?.Tag == KnownAtoms.Optgroup)
                parent = parent.Parent as Element;
            return parent?.Tag == KnownAtoms.Select ? Of(parent) : null;
        }

        private static bool IsCollapsed(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (Element.IsSpace(text[i]) && (text[i] != ' ' || i == 0 || i == text.Length - 1 || text[i - 1] == ' '))
                    return false;
            }
            return true;
        }

        /// <summary>Whether the option's text, white space collapsed and trimmed, is <paramref name="label"/>.</summary>
        private static bool CollapsesTo(Element option, string label)
        {
            int at = 0;
            bool space = false;
            return Walk(option, label, ref at, ref space) && at == label.Length;

            static bool Walk(ParentNode node, string label, ref int at, ref bool space)
            {
                for (Node child = node.FirstChild; child != null; child = child.NextSibling)
                {
                    if (child is Element element)
                    {
                        if (!Walk(element, label, ref at, ref space))
                            return false;
                        continue;
                    }
                    if (child is not TextNode text)
                        continue;
                    foreach (char c in text.Data)
                    {
                        if (Element.IsSpace(c))
                        {
                            space = at > 0;
                            continue;
                        }
                        if (space && (at >= label.Length || label[at++] != ' '))
                            return false;
                        space = false;
                        if (at >= label.Length || label[at++] != c)
                            return false;
                    }
                }
                return true;
            }
        }

        /// <summary>A disabled option, or one in a disabled optgroup: it cannot be chosen.</summary>
        public static bool OptionDisabled(Element option)
            => option.GetAttribute(KnownAtoms.Disabled) != null
               || (option.Parent is Element group && group.Tag == KnownAtoms.Optgroup && group.GetAttribute(KnownAtoms.Disabled) != null);

        /// <summary>Whether the select's list is open.</summary>
        public bool Open { get; internal set; }

        /// <summary>The option the open list highlights (by keys or the pointer); null when none, or once it is no longer an option of the select.</summary>
        public Element Highlight
        {
            get => HasOption(_highlight) ? _highlight : null;
            internal set => _highlight = value;
        }

        /// <summary>A text control shows its placeholder while it holds nothing.</summary>
        public bool ShowsPlaceholder => IsText && _value.Length == 0 && Placeholder != null;

        public string Placeholder => Element.GetAttribute(KnownAtoms.Placeholder);

        /// <summary>The element's control, made on first use; null for an element that is not one.</summary>
        public static FormControl Of(Element element)
        {
            if (element.ControlState != null)
                return element.ControlState;
            ControlKind kind = KindOf(element);
            if (kind == ControlKind.None)
                return null;
            var control = element.ControlState = new FormControl(element, kind, previous: null);
            if (element.FeedId != 0)
                element.Document.Feed.ControlMade(control);
            return control;
        }

        /// <summary>The element's <c>type</c> changed: its control is made anew, keeping the value between text types and the checkedness between checkable ones.</summary>
        internal static void Retype(Element element)
        {
            FormControl previous = element.ControlState;
            ControlKind kind = KindOf(element);
            element.ControlState = kind == ControlKind.None ? null : new FormControl(element, kind, previous);
        }

        public static ControlKind KindOf(Element element)
        {
            if (element.Tag == KnownAtoms.Textarea)
                return ControlKind.TextArea;
            if (element.Tag == KnownAtoms.Select)
                return ControlKind.Select;
            if (element.Tag != KnownAtoms.Input)
                return ControlKind.None;
            return TypeIs(element, "checkbox") ? ControlKind.Checkbox
                : TypeIs(element, "radio") ? ControlKind.Radio
                : TypeIs(element, "button") || TypeIs(element, "submit") || TypeIs(element, "reset") ? ControlKind.InputButton
                : TypeIs(element, "hidden") ? ControlKind.Hidden
                : ControlKind.TextField;
        }

        private static bool TypeIs(Element element, string type) => string.Equals(element.GetAttribute(KnownAtoms.Type), type, StringComparison.OrdinalIgnoreCase);

        private static string TextOf(Element element)
        {
            var text = new System.Text.StringBuilder();
            for (Node child = element.FirstChild; child != null; child = child.NextSibling)
            {
                if (child is TextNode node)
                    text.Append(node.Data);
            }
            string value = text.ToString();
            return value.StartsWith('\n') ? value[1..] : value;         // HTML drops a text area's first newline
        }

        /// <summary>A select's options as <see cref="Options"/> walks them: enumerated without allocating.</summary>
        public readonly struct OptionList(FormControl select) : IEnumerable<Element>
        {
            public Enumerator GetEnumerator() => new Enumerator(select);

            IEnumerator<Element> IEnumerable<Element>.GetEnumerator() => GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            public struct Enumerator(FormControl select) : IEnumerator<Element>
            {
                private bool _started;

                public Element Current { get; private set; }

                object IEnumerator.Current => Current;

                public bool MoveNext()
                {
                    if (_started && Current == null)
                        return false;
                    _started = true;
                    Current = select.NextOption(Current);
                    return Current != null;
                }

                public void Reset() => (_started, Current) = (false, null);

                public readonly void Dispose()
                {
                }
            }
        }
    }
}
