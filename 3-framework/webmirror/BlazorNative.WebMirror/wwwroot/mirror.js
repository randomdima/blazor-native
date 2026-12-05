// Blazor Native's web mirror, the viewer's side (Web-Mirror-Plan.md WM1–WM4). Runs only in a viewer's browser, as
// blazor.web.js does for Blazor Server; the native app runs no script. It reads the app's batches in the mirror's
// encoding (MirrorEncoding.cs) from a WebSocket and applies them to its page (at the top, a frame at the app's viewport, scaled): the tree, attributes, text, the head,
// control state (WM2: value, caret and selection, checkedness, the chosen option, a details' or dialog's open), the app's
// focus and scroll calls, and the app's URL in the address bar and this page's history. It sends back, as the
// encoding's events, what the document listens to (its elements' event attributes, kept as data), a control's input
// and change with its state, a details' or dialog's own toggle, and keys to the focused element; Back and Forward as
// Navigate messages. The app's handlers run natively and their changes come back as batches. It reconnects when the
// socket drops, and holds a pointer move to the next animation frame (WM4). In a frame of a viewer's page it mirrors the
// view the frame shows, over a connection of its own (WM5).
(() => {
    "use strict";

    const OLDEST = 1, NEWEST = 5;                               // the encoding versions read, as MirrorEncoding's
    const VERSION = 5;                                          // the version written
    const BATCH = 1, EVENTS = 2, CLOSE = 4, NAVIGATE = 5;
    const SVG = "http://www.w3.org/2000/svg", HTML = "http://www.w3.org/1999/xhtml";
    const DOCUMENT = 1;

    // A frame of a viewer's page shows a view (WM5): the app names it by the frame's path, and mirrors that view's document.
    const framed = window.top !== window;
    let frameBase = null;                                       // a framed view's base path, from its Location
    let doc = document;                                         // the document mirrored into: at the top, #bn-page's

    // Per connection: a connection's first batch describes the document whole and starts them again (start).
    const nodes = new Map();                                    // the app's node ids to this document's nodes
    const ids = new WeakMap();
    const names = [];                                           // the connection's names, by index
    const marks = [];                                           // by name index: what an event attribute says (mark), or null
    const masks = new WeakMap();                                // an element to its marks: [listen, prevent, stop], bits by TYPES
    const utf8 = new TextDecoder("utf-8");
    const utf8Out = new TextEncoder();

    let applied = 0;                                            // the last batch applied
    let sent = 0;                                               // the last event sent
    let acknowledged = 0;                                       // the last event whose answer has begun
    let changedBy = new WeakMap();                              // a control to the last event that carried its state

    // Newer wins (Mirror-Plan.md ER12): a control's state from the app is dropped while the app has not yet answered the
    // event that carried this viewer's change to it; the answer brings the app's value.
    function pending(control) {
        return (changedBy.get(control) ?? 0) > acknowledged;
    }

    // Reconnect (Web-Mirror-Plan.md WM4): after the socket drops (the app restarted, the network, or the app dropped this
    // viewer for falling behind), a new connection after a delay doubling from 250 ms to 8 s, which takes a fresh snapshot.
    const SOCKET = `${location.protocol === "https:" ? "wss" : "ws"}://${location.host}/_blazor-native/mirror${framed ? "?frame=" + encodeURIComponent(location.pathname) : ""}`;
    let socket = null;
    let retry = 0;                                              // ms before the next attempt; 0 once a batch came
    let failed = false;                                         // a message this viewer cannot read: no reconnecting

    function connect() {
        socket = new WebSocket(SOCKET);
        socket.binaryType = "arraybuffer";
        socket.onmessage = event => {
            try {
                read(new Uint8Array(event.data));
            } catch (error) {
                fail(error.message);
            }
        };
        socket.onclose = event => {
            heldMove = null;
            if (failed)
                return;
            retry = Math.min(Math.max(2 * retry, 250), 8000);
            console.info(`Blazor Native web mirror: the connection closed (${event.code}${event.reason ? ": " + event.reason : ""}); connecting again in ${retry} ms`);
            setTimeout(connect, retry);
        };
    }

    function fail(message) {
        console.error(`Blazor Native web mirror: ${message}`);
        failed = true;
        socket.close();
        const body = document.createElement("body");
        body.textContent = `This page mirrors a Blazor Native app, and cannot show it: ${message}`;
        const html = document.createElement("html");
        html.appendChild(body);
        for (const child of [...document.childNodes])
            if (child.nodeType !== Node.DOCUMENT_TYPE_NODE)
                document.removeChild(child);
        document.appendChild(html);
    }

    class Reader {
        constructor(bytes) {
            this.bytes = bytes;
            this.at = 0;
        }
        get end() { return this.at >= this.bytes.length; }
        byte() {
            if (this.at >= this.bytes.length)
                throw new Error("a mirror message ends inside a record");
            return this.bytes[this.at++];
        }
        uint() {
            let value = 0;
            for (let shift = 0; shift < 35; shift += 7) {
                const b = this.byte();
                value += (b & 0x7F) * 2 ** shift;
                if (b < 0x80)
                    return value;
            }
            throw new Error("a mirror message's number runs past 32 bits");
        }
        float() {
            if (this.at + 4 > this.bytes.length)
                throw new Error("a mirror message ends inside a record");
            const value = new DataView(this.bytes.buffer, this.bytes.byteOffset + this.at, 4).getFloat32(0, true);
            this.at += 4;
            return value;
        }
        string() {
            const length = this.uint();
            if (length === 0)
                return null;
            const end = this.at + length - 1;
            if (end > this.bytes.length)
                throw new Error("a mirror message ends inside a record");
            const value = utf8.decode(this.bytes.subarray(this.at, end));
            this.at = end;
            return value;
        }
    }

    function read(bytes) {
        if (bytes.length < 8 || bytes[0] !== 0x42 || bytes[1] !== 0x4E || bytes[2] !== 0x4D || bytes[3] !== 0x52)
            throw new Error("not a mirror message: it does not start with the mirror's header (BNMR)");
        const version = bytes[4] | bytes[5] << 8;
        if (version < OLDEST || version > NEWEST)
            throw new Error(`a mirror message of encoding version ${version}; this viewer reads versions ${OLDEST} to ${NEWEST}`);
        const reader = new Reader(bytes);
        reader.at = 8;
        switch (bytes[6]) {
            case BATCH:
                batch(reader);
                break;
            case CLOSE:
                console.info(`Blazor Native web mirror: ${reader.string() ?? "closed"}`);
                break;
            default:
                throw new Error(`a viewer does not take mirror messages of kind ${bytes[6]}`);
        }
    }

    function batch(reader) {
        const sequence = reader.uint();
        reader.byte();                                          // flags: a frame asked for, which a viewer has nothing to do with
        if (sequence === 1)
            start();
        applied = sequence;
        let moved = null;                                       // the batch's Location: [url, base, the app's history index]
        while (!reader.end) {
            const op = reader.byte();
            switch (op) {
                case 1: { const defined = reader.string(); names.push(defined); marks.push(defined === null ? null : mark(defined)); break; }
                case 2: { const id = reader.uint(); add(id, create(name(reader.uint()))); break; }
                case 3: { const id = reader.uint(); add(id, doc.createTextNode(reader.string() ?? "")); break; }
                case 4: { const id = reader.uint(); add(id, doc.createComment(reader.string() ?? "")); break; }
                case 5: { const id = reader.uint(), parent = reader.uint(), before = reader.uint(); insert(node(id), node(parent), before === 0 ? null : node(before)); break; }
                case 6: node(reader.uint()).remove(); break;
                case 7: { const element = node(reader.uint()), index = reader.uint(), attribute = name(index), value = reader.string() ?? ""; if (marks[index]) setMark(element, marks[index], true); else if (stateOpen(element, attribute, true)) set(element, attribute, baseOf(element, attribute, value)); break; }
                case 8: { const element = node(reader.uint()), index = reader.uint(), attribute = name(index); if (marks[index]) setMark(element, marks[index], false); else if (stateOpen(element, attribute, false)) element.removeAttribute(attribute); break; }
                case 9: { const text = node(reader.uint()); text.data = reader.string() ?? ""; break; }
                case 10: { const control = node(reader.uint()), value = reader.string() ?? ""; if (holdsValue(control) && !pending(control)) setValue(control, value); break; }
                case 11: { const control = node(reader.uint()); if (!pending(control)) control.checked = true; break; }
                case 12: { const control = node(reader.uint()); if (!pending(control)) control.checked = false; break; }
                case 13: { const control = node(reader.uint()), anchor = reader.uint(), focus = reader.uint(); if (holdsValue(control) && !pending(control)) setSelection(control, anchor, focus); break; }
                case 14: { const select = node(reader.uint()), option = reader.uint(); if (option !== 0 && !pending(select)) node(option).selected = true; break; }
                case 15: nodes.delete(reader.uint()); break;
                case 32: acknowledged = reader.uint(); break;
                case 33: { const element = node(reader.uint()), preventScroll = reader.byte() !== 0; call(() => element.focus({ preventScroll })); break; }
                case 34: { const element = node(reader.uint()); call(() => element.blur()); break; }
                case 35: { const element = node(reader.uint()), start = reader.byte() !== 0; element.scrollIntoView({ block: start ? "start" : "nearest", inline: "nearest" }); break; }
                case 36: reader.uint(); break;                                          // a measurement: never asked of viewers
                case 37: { const url = reader.string(), base = reader.string(); if (base !== null) frameBase = new URL(base).pathname; moved = [url, base, undefined]; break; }
                case 38: { const index = reader.uint(); if (moved !== null) moved[2] = index; break; }
                case 39: { viewport = [reader.float(), reader.float()]; fit(); break; }
                default: throw new Error(`a mirror batch holds an unknown record ${op}`);
            }
        }
        if (moved !== null)
            follow(...moved);
        if (doc !== document && document.title !== doc.title)
            document.title = doc.title;
        retry = 0;
    }

    // A connection's first batch describes the whole document: this page's tree goes, its doctype stays, and what the
    // last connection numbered or named starts again.
    function start() {
        names.length = 0;
        marks.length = 0;
        sent = 0;
        acknowledged = 0;
        changedBy = new WeakMap();
        fresh = true;
        nodes.clear();
        for (const child of [...doc.childNodes])
            if (child.nodeType !== Node.DOCUMENT_TYPE_NODE)
                doc.removeChild(child);
        nodes.set(DOCUMENT, doc);
    }

    function name(index) {
        if (index >= names.length)
            throw new Error(`a mirror batch names ${index}, which it has not defined`);
        return names[index];
    }

    function node(id) {
        const found = nodes.get(id);
        if (found === undefined)
            throw new Error(`a mirror batch names node ${id}, which it has not made`);
        return found;
    }

    function add(id, made) {
        nodes.set(id, made);
        ids.set(made, id);
    }

    // A script made by parsing is marked as started, so neither its source nor its text ever runs here (natively none does).
    function create(tag) {
        if (tag.toLowerCase() === "script") {
            const holder = doc.createElement("div");
            holder.innerHTML = "<script></script>";
            return holder.firstChild;
        }
        try {
            return doc.createElement(tag);
        } catch {
            return doc.createElement("bn-unnamed");     // a name the DOM refuses: shown, and unequal
        }
    }

    // Controls whose value is their own (HTML's "value" mode); on a checkbox and the like, setting it writes the attribute.
    const DEFAULT_VALUE = new Set(["checkbox", "radio", "hidden", "submit", "button", "reset", "image", "file"]);
    function holdsValue(control) {
        return control.localName === "textarea" || control.localName === "select"
            || control.localName === "input" && !DEFAULT_VALUE.has(control.type);
    }

    // The app's value; in the field this viewer is at, the caret and selection stay in the text around the change
    // (MirrorApplier.SetKeepingCaret's rule), where setting the value alone would move them to its end.
    function setValue(control, value) {
        const old = control.value;
        if (old === value)
            return;
        const range = control === doc.activeElement ? selection(control) : null;
        control.value = value;
        if (range === null)
            return;
        let prefix = 0;
        const limit = Math.min(old.length, value.length);
        while (prefix < limit && old[prefix] === value[prefix])
            prefix++;
        let suffix = 0;
        while (suffix < limit - prefix && old[old.length - 1 - suffix] === value[value.length - 1 - suffix])
            suffix++;
        const map = position => position <= prefix ? position
            : position >= old.length - suffix ? value.length - (old.length - position)
            : value.length - suffix;
        control.setSelectionRange(map(range.start), map(range.end), range.direction);
    }

    // A text control's selection; null for a select, or a type whose selection the browser does not expose (email, number).
    function selection(control) {
        try {
            return typeof control.selectionStart !== "number" ? null : { start: control.selectionStart, end: control.selectionEnd, direction: control.selectionDirection };
        } catch {
            return null;
        }
    }

    // The app's selection, its anchor and focus as the engine's: a focus before the anchor selects backward.
    function setSelection(control, anchor, focus) {
        if (selection(control) === null)
            return;
        const start = Math.min(anchor, focus), end = Math.max(anchor, focus);
        if (control.selectionStart !== start || control.selectionEnd !== end)
            control.setSelectionRange(start, end, focus < anchor ? "backward" : "forward");
    }

    // The app's focus and blur, done here as natively: the focus events they raise ran there already, so they are not sent.
    const FOCUS_EVENTS = new Set(["focus", "blur", "focusin", "focusout"]);
    let calling = false;
    function call(action) {
        calling = true;
        try {
            action();
        } finally {
            calling = false;
        }
    }

    // A details' or dialog's open is control state here, as the browser toggles it itself. What the app said last tells
    // the browser's own toggle from the one that applying it sets off.
    const appOpen = new WeakMap();
    function openable(element) {
        return element.localName === "details" || element.localName === "dialog";
    }
    function stateOpen(element, attribute, on) {
        if (attribute !== "open" || !openable(element))
            return true;
        if (pending(element))
            return false;
        appOpen.set(element, on);
        return true;
    }

    // A view's base names its root (Mirror-Plan.md N6: <base href="/"> is /apps/{name}/), so in a frame it is the view's
    // base path, where the view's links and files are on this server.
    function baseOf(element, attribute, value) {
        return framed && frameBase !== null && attribute === "href" && element.localName === "base" ? frameBase : value;
    }

    // A live image (bn-live:NAME, Mirror-Plan.md N7) resolves only in the engine: a viewer's img gets no src, so nothing
    // loads or shows broken, and data-bn-live names it for a placeholder the page's CSS may draw.
    const LIVE = "bn-live:";
    function set(element, attribute, value) {
        try {
            if (attribute === "src" && element.localName === "img") {
                if (value.startsWith(LIVE)) {
                    element.removeAttribute("src");
                    element.setAttribute("data-bn-live", value.slice(LIVE.length));
                    return;
                }
                element.removeAttribute("data-bn-live");
            }
            element.setAttribute(attribute, value);
        } catch {
            // a name the DOM refuses is left out
        }
    }

    // The engine's elements have no namespace; here an element under svg is made again in SVG's, as a parser would make it.
    function insert(child, parent, before) {
        if (child.nodeType === Node.ELEMENT_NODE && child.namespaceURI === HTML && (child.localName === "svg" || inSvg(parent)))
            child = toSvg(child);
        parent.insertBefore(child, before);
    }

    function inSvg(parent) {
        return parent.nodeType === Node.ELEMENT_NODE && parent.namespaceURI === SVG && parent.localName !== "foreignObject";
    }

    function toSvg(element) {
        const made = doc.createElementNS(SVG, element.localName);
        for (const attribute of element.attributes)
            set(made, attribute.name, attribute.value);
        while (element.firstChild) {
            let child = element.firstChild;
            element.removeChild(child);
            if (child.nodeType === Node.ELEMENT_NODE && child.namespaceURI === HTML && made.localName !== "foreignObject")
                child = toSvg(child);
            made.appendChild(child);
        }
        const id = ids.get(element);
        if (id !== undefined)
            add(id, made);
        if (masks.has(element))
            masks.set(made, masks.get(element));
        element.parentNode?.replaceChild(made, element);
        return made;
    }

    // ---- events back to the app ----

    // The engine's named keys (MirrorNames.cs); any other key crosses as the character it types.
    const KEYS = new Set(["Tab", "Enter", "Escape", " ", "Backspace", "Delete", "ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown", "Home", "End", "PageUp", "PageDown"]);

    // The event types the engine raises (MirrorNames.cs), each a bit of a mark; Razor's mouse names are the pointer
    // events, as the engine raises one event for both.
    const TYPES = ["pointermove", "pointerdown", "pointerup", "click", "keydown", "keyup", "focus", "blur", "change", "input", "wheel",
        "pointerover", "pointerout", "pointerenter", "pointerleave", "focusin", "focusout", "gotpointercapture", "lostpointercapture"];
    const BIT = new Map(TYPES.map((type, i) => [type, 1 << i]));
    const MOUSE = { mousedown: "pointerdown", mouseup: "pointerup", mousemove: "pointermove", mouseover: "pointerover", mouseout: "pointerout", mouseenter: "pointerenter", mouseleave: "pointerleave" };
    const LISTEN = 0, PREVENT = 1, STOP = 2;
    const PREVENT_PREFIX = "__internal_preventDefault_", STOP_PREFIX = "__internal_stopPropagation_";

    // What an attribute says of its element's events, as MirrorNames.Attribute reads it: [kind, bit]; null for another attribute.
    function mark(attribute) {
        let kind = LISTEN;
        if (attribute.startsWith(PREVENT_PREFIX)) {
            kind = PREVENT;
            attribute = attribute.slice(PREVENT_PREFIX.length);
        } else if (attribute.startsWith(STOP_PREFIX)) {
            kind = STOP;
            attribute = attribute.slice(STOP_PREFIX.length);
        }
        if (!attribute.startsWith("on"))
            return null;
        const bit = BIT.get(MOUSE[attribute.slice(2)] ?? attribute.slice(2));
        return bit === undefined ? null : [kind, bit];
    }

    function setMark(element, [kind, bit], on) {
        let mask = masks.get(element);
        if (mask === undefined)
            masks.set(element, mask = [0, 0, 0]);
        mask[kind] = on ? mask[kind] | bit : mask[kind] & ~bit;
    }

    // Blazor's event delegation, the viewer's half (MirrorApplier.OnEvent's): from the target out (the target alone for an
    // event that does not bubble), an element's marks prevent the default or end the walk; whether an element on the walk
    // listens. A control's input and change always cross, so the app's control holds what the person did.
    function listened(event, target) {
        const bit = BIT.get(event.type);
        let listens = event.type === "input" || event.type === "change";
        for (let element = target; isElement(element); element = event.bubbles ? element.parentElement : null) {
            const mask = masks.get(element);
            if (mask === undefined)
                continue;
            listens ||= (mask[LISTEN] & bit) !== 0;
            if (mask[PREVENT] & bit)
                event.preventDefault();
            if (mask[STOP] & bit)
                break;
        }
        return listens;
    }

    class Writer {
        constructor() {
            this.bytes = [];
        }
        byte(value) { this.bytes.push(value & 0xFF); }
        uint(value) {
            value = Math.max(0, Math.floor(value));
            while (value >= 0x80) {
                this.bytes.push(value % 0x80 | 0x80);
                value = Math.floor(value / 0x80);
            }
            this.bytes.push(value);
        }
        int(value) { this.uint(value < 0 ? -2 * value - 1 : 2 * value); }
        float(value) {
            const view = new DataView(new ArrayBuffer(4));
            view.setFloat32(0, value, true);
            for (let i = 0; i < 4; i++)
                this.bytes.push(view.getUint8(i));
        }
        string(value) {
            const bytes = utf8Out.encode(value);
            this.uint(bytes.length + 1);
            for (const b of bytes)
                this.bytes.push(b);
        }
        header(kind) { this.bytes.push(0x42, 0x4E, 0x4D, 0x52, VERSION & 0xFF, VERSION >> 8, kind, 0); }
    }

    // The wheel's turn in the engine's notches: Chromium's 100 px or 3 lines a notch.
    function notches(delta, mode) {
        if (!delta)
            return 0;
        return Math.sign(delta) * Math.max(1, Math.round(Math.abs(delta) / (mode === 0 ? 100 : mode === 1 ? 3 : 1)));
    }

    // A listened pointer move waits for the next frame, where a later one replaces it (Web-Mirror-Plan.md WM4): moves come
    // at the input's rate, and the app needs the latest; any other event sends it first, so the order holds.
    let heldMove = null;
    function send(type, event, target) {
        if (calling && FOCUS_EVENTS.has(type))
            return;
        if (type === "pointermove") {
            if (heldMove === null)
                requestAnimationFrame(sendMove);
            heldMove = [event, target];
            return;
        }
        sendMove();
        write(type, event, target);
    }

    function sendMove() {
        if (heldMove === null)
            return;
        const [event, target] = heldMove;
        heldMove = null;
        write("pointermove", event, target);
    }

    function write(type, event, target) {
        const id = target && ids.get(target);
        if (id === undefined || socket.readyState !== WebSocket.OPEN)
            return;
        const w = new Writer();
        w.header(EVENTS);
        w.uint(applied);
        w.byte(64);
        w.uint(++sent);
        w.uint(id);
        w.string(type);
        w.float(event.clientX ?? 0);
        w.float(event.clientY ?? 0);
        // The target's box here, which the app maps the point through into its own layout of the target: this page is
        // laid out at this window's size, the app's at its own, and the app's listeners measure there. All 0: no point.
        const box = event.clientX === undefined ? null : target.getBoundingClientRect();
        w.float(box?.x ?? 0);
        w.float(box?.y ?? 0);
        w.float(box?.width ?? 0);
        w.float(box?.height ?? 0);
        w.int(event.button ?? 0);
        const key = event.key ?? "";
        w.string(KEYS.has(key) ? key : "");
        w.uint([...key].length === 1 ? key.codePointAt(0) : 0);
        w.uint((event.shiftKey ? 1 : 0) | (event.ctrlKey ? 2 : 0) | (event.altKey ? 4 : 0) | (event.metaKey ? 8 : 0));
        w.int(notches(event.deltaX, event.deltaMode));
        w.int(notches(event.deltaY, event.deltaMode));
        w.byte(event.pointerType === "touch" ? 1 : 0);
        // A prevented click leaves a box as it was, though the browser shows it toggled while the click is dispatched.
        if (type === "click" && event.defaultPrevented && target.localName === "input" && (target.type === "checkbox" || target.type === "radio"))
            w.byte(0);
        else
            state(w, target);
        socket.send(new Uint8Array(w.bytes));
    }

    // The target's control state as this browser's default action left it, which the app's control takes first.
    function state(w, target) {
        if (target.localName === "input" && (target.type === "checkbox" || target.type === "radio")) {
            w.byte(2);
            w.byte(target.checked ? 1 : 0);
        } else if (openable(target)) {
            w.byte(2);
            w.byte(target.open ? 1 : 0);
        } else if (target.localName === "select") {
            w.byte(3);
            const option = target.selectedOptions[0];
            w.uint(option ? ids.get(option) ?? 0 : 0);
        } else if (holdsValue(target)) {
            w.byte(1);
            w.string(target.value);
            // A type without a selection (email, number) has its caret at the end.
            const range = selection(target) ?? { start: target.value.length, end: target.value.length, direction: "none" };
            const backward = range.direction === "backward";
            w.uint(backward ? range.end : range.start);
            w.uint(backward ? range.start : range.end);
        } else {
            w.byte(0);
            return;
        }
        changedBy.set(target, sent);
    }

    function listen(page) {
        // Every event the engine raises, caught first and sent where the document listens; hover, focus and scrolling stay
        // this viewer's own. Links and forms are the app's to follow: the browser's own following is prevented, and the click
        // crosses (the root listens, as blazor.web.js does on the document).
        for (const type of TYPES) {
            const key = type === "keydown" || type === "keyup";
            page.addEventListener(type, event => {
                const target = key ? page.activeElement ?? event.target : event.target;
                if (type === "click" && isElement(event.target) && event.target.closest("a[href]"))
                    event.preventDefault();
                if (isElement(target) && listened(event, target))
                    send(type, event, target);
            }, { capture: true, passive: false });
        }
        page.addEventListener("submit", event => event.preventDefault(), true);

        // Control state the browser changes on its own (WM2, Web-Mirror-Plan.md §7): autofill, a spelling fix, a picker fire
        // input and change above, which carry it; a details' or dialog's own toggle crosses as its state; what would change
        // state with no event the app sees (a form's reset) or show what the window does not (validation's bubbles) is prevented.
        for (const type of ["toggle", "close"])
            page.addEventListener(type, event => {
                const target = event.target;
                if (isElement(target) && openable(target) && target.open !== (appOpen.get(target) ?? false))
                    send("toggle", event, target);
            }, true);
        page.addEventListener("reset", event => event.preventDefault(), true);
        page.addEventListener("invalid", event => event.preventDefault(), true);
    }


    // ---- the app's URL and this page's history ----

    let appBase = null;                                         // the app's base, as its last Location said
    let fresh = false;                                          // the connection's first Location not yet followed

    // This page's history entries since the connection's first Location, in order, each with the app's history index and
    // the URL there (Web-Mirror-Plan.md WM4). Entries from before (another connection's, the page's before a reload) are
    // never stepped to: their generation is another.
    let entries = [];
    let generation = 0;
    let stepping = null;                                        // a step this script took, its popstate not yet come: the Location to follow after

    // Where this page's history is among entries; -1 at an entry not of this connection.
    function position() {
        const state = history.state;
        return state?.bn === true && state.generation === generation && state.position < entries.length ? state.position : -1;
    }

    // The app's URL on this server: the same path under the app's base; the address bar follows without loading a page,
    // and this page's history follows the app's: its entry replaced where the app replaced (or did not take this viewer's
    // step), a step back or forward where this page has the entry of the app's index and URL (the app's own Back, or its
    // refusal of this viewer's), a new entry where the app went past this one.
    function follow(url, base, index, step = true) {
        if (url === null || base === null || !url.startsWith(base))
            return;
        appBase = base;
        const here = new URL(url.slice(base.length), location.origin + new URL(base).pathname).href;
        if (stepping !== null) {
            stepping.then = [url, base, index];
            return;
        }
        const at = fresh ? -1 : position();
        fresh = false;
        if (at < 0) {
            generation++;
            entries = [{ index, here }];
            history.replaceState({ bn: true, generation, position: 0 }, "", here);
            return;
        }
        const current = entries[at];
        if (index === undefined ? here === current.here : index === current.index) {
            entries[at] = { index, here };
            history.replaceState(history.state, "", here);
            return;
        }
        const target = index === undefined ? -1 : entries.findIndex(entry => entry.index === index && entry.here === here);
        if (step && target >= 0) {
            stepping = { then: [url, base, index], timer: setTimeout(stepped, 1000) };
            history.go(target - at);
        } else if (index === undefined || index > current.index) {
            entries.length = at + 1;
            entries.push({ index, here });
            history.pushState({ bn: true, generation, position: at + 1 }, "", here);
        } else {
            entries[at] = { index, here };
            history.replaceState(history.state, "", here);
        }
    }

    // The step arrived (its popstate), or did not within a second: the app's last Location followed where this page is,
    // with no step again.
    function stepped() {
        clearTimeout(stepping.timer);
        const then = stepping.then;
        stepping = null;
        follow(...then, false);
    }

    // Back or Forward here: the app goes to that entry's URL (by its own history's step when that entry is there), and
    // every side follows.
    window.addEventListener("popstate", event => {
        if (stepping !== null) {
            stepped();
            return;
        }
        if (event.state?.bn !== true || appBase === null || socket.readyState !== WebSocket.OPEN)
            return;
        const under = location.origin + new URL(appBase).pathname;
        if (!location.href.startsWith(under))
            return;
        const w = new Writer();
        w.header(NAVIGATE);
        w.string(appBase + location.href.slice(under.length));
        socket.send(new Uint8Array(w.bytes));
    });

    // An element of the page's document, which is another window's at the top: instanceof would not see it.
    function isElement(node) {
        return node !== null && typeof node === "object" && node.nodeType === Node.ELEMENT_NODE;
    }

    // ---- the app's viewport ----

    // At the top, the page is laid out at the app's viewport (Web-Mirror-Plan.md §9, viewer viewport): its document is a
    // frame's (#bn-page), as large as the app's viewport in CSS px and scaled to fit this window, so every length the app
    // computes from its own layout is right here, and the point an event carries is in the app's layout already. This
    // document keeps the address bar, the history and the title. A frame of a view is laid out by its frame element.
    let frame = null;
    let viewport = null;                                        // the app's [width, height], from its Viewport record

    function fit() {
        if (frame === null)
            return;
        const [width, height] = viewport ?? [innerWidth, innerHeight];
        const scale = Math.min(innerWidth / width, innerHeight / height);
        Object.assign(frame.style, {
            width: `${width}px`, height: `${height}px`, transform: `scale(${scale})`,
            left: `${Math.max(0, (innerWidth - width * scale) / 2)}px`, top: `${Math.max(0, (innerHeight - height * scale) / 2)}px`,
        });
    }

    if (framed) {
        listen(document);
        connect();
    } else {
        for (const child of [...document.childNodes])
            if (child.nodeType !== Node.DOCUMENT_TYPE_NODE)
                document.removeChild(child);
        const html = document.createElement("html"), head = document.createElement("head"), body = document.createElement("body");
        const style = document.createElement("style");
        style.textContent = "html, body { margin: 0; height: 100%; overflow: hidden; background: #d1d5db; } #bn-page { position: absolute; border: 0; transform-origin: 0 0; background: #ffffff; }";
        head.appendChild(style);
        frame = document.createElement("iframe");
        frame.id = "bn-page";
        frame.srcdoc = "<!DOCTYPE html>";                      // no quirks mode; its base URL is this page's
        body.appendChild(frame);
        html.append(head, body);
        document.appendChild(html);
        fit();
        addEventListener("resize", fit);
        frame.addEventListener("load", () => {
            doc = frame.contentDocument;
            // The engine's scrollbars overlay the page, so the root's takes no width here either.
            const sheet = new frame.contentWindow.CSSStyleSheet();
            sheet.replaceSync("html { scrollbar-width: none; }");
            doc.adoptedStyleSheets = [sheet];
            listen(doc);
            connect();
        }, { once: true });
    }
})();
