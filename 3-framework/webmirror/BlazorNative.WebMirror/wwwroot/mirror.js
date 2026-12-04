// Blazor Native's web mirror, the viewer's side (Web-Mirror-Plan.md WM1). Runs only in a viewer's browser, as
// blazor.web.js does for Blazor Server; the native app runs no script. It reads the app's batches in the mirror's
// encoding (MirrorEncoding.cs) from a WebSocket and applies them to this document: the tree, attributes, text, the head,
// and the app's URL by history.replaceState. It sends back, as the encoding's events, clicks, a control's input and
// change with its value or checkedness, and keys to the focused element (WM3's first part); the app's handlers run
// natively and their changes come back as batches.
(() => {
    "use strict";

    const OLDEST = 1, NEWEST = 3;                               // the encoding versions read, as MirrorEncoding's
    const VERSION = 3;                                          // the version written
    const BATCH = 1, EVENTS = 2, CLOSE = 4;
    const SVG = "http://www.w3.org/2000/svg", HTML = "http://www.w3.org/1999/xhtml";
    const DOCUMENT = 1;

    // A page framed in itself would mirror the app again inside the frame: nested documents are WM5's.
    if (window.top !== window)
        return;

    const nodes = new Map();                                    // the app's node ids to this document's nodes
    const ids = new WeakMap();
    const names = [];                                           // the connection's names, by index
    const utf8 = new TextDecoder("utf-8");
    const utf8Out = new TextEncoder();

    let applied = 0;                                            // the last batch applied
    let sent = 0;                                               // the last event sent
    let acknowledged = 0;                                       // the last event whose answer has begun
    const changedBy = new WeakMap();                            // a control to the last event that carried its state

    // Newer wins (Mirror-Plan.md ER12): a control's state from the app is dropped while the app has not yet answered the
    // event that carried this viewer's change to it; the answer brings the app's value.
    function pending(control) {
        return (changedBy.get(control) ?? 0) > acknowledged;
    }

    const socket = new WebSocket(`${location.protocol === "https:" ? "wss" : "ws"}://${location.host}/_blazor-native/mirror`);
    socket.binaryType = "arraybuffer";
    socket.onmessage = event => {
        try {
            read(new Uint8Array(event.data));
        } catch (error) {
            fail(error.message);
        }
    };
    socket.onclose = event => console.info(`Blazor Native web mirror: the connection closed (${event.code}${event.reason ? ": " + event.reason : ""})`);

    function fail(message) {
        console.error(`Blazor Native web mirror: ${message}`);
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
        while (!reader.end) {
            const op = reader.byte();
            switch (op) {
                case 1: names.push(reader.string()); break;
                case 2: { const id = reader.uint(); add(id, create(name(reader.uint()))); break; }
                case 3: { const id = reader.uint(); add(id, document.createTextNode(reader.string() ?? "")); break; }
                case 4: { const id = reader.uint(); add(id, document.createComment(reader.string() ?? "")); break; }
                case 5: { const id = reader.uint(), parent = reader.uint(), before = reader.uint(); insert(node(id), node(parent), before === 0 ? null : node(before)); break; }
                case 6: node(reader.uint()).remove(); break;
                case 7: { const element = node(reader.uint()), attribute = name(reader.uint()); set(element, attribute, reader.string() ?? ""); break; }
                case 8: { const element = node(reader.uint()); element.removeAttribute(name(reader.uint())); break; }
                case 9: { const text = node(reader.uint()); text.data = reader.string() ?? ""; break; }
                case 10: { const control = node(reader.uint()), value = reader.string() ?? ""; if (holdsValue(control) && !pending(control)) control.value = value; break; }
                case 11: { const control = node(reader.uint()); if (!pending(control)) control.checked = true; break; }
                case 12: { const control = node(reader.uint()); if (!pending(control)) control.checked = false; break; }
                case 13: reader.uint(); reader.uint(); reader.uint(); break;           // a selection: WM2's
                case 14: { const select = node(reader.uint()), option = reader.uint(); if (option !== 0 && !pending(select)) node(option).selected = true; break; }
                case 15: nodes.delete(reader.uint()); break;
                case 32: acknowledged = reader.uint(); break;
                case 33: case 35: reader.uint(); reader.byte(); break;                  // focus, scroll into view: WM2's
                case 34: case 36: reader.uint(); break;                                 // blur, a measurement: never asked of viewers
                case 37: { const url = reader.string(), base = reader.string(); follow(url, base); break; }
                default: throw new Error(`a mirror batch holds an unknown record ${op}`);
            }
        }
    }

    // The first batch describes the whole document: this page's tree goes, its doctype stays.
    function start() {
        nodes.clear();
        for (const child of [...document.childNodes])
            if (child.nodeType !== Node.DOCUMENT_TYPE_NODE)
                document.removeChild(child);
        nodes.set(DOCUMENT, document);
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
            const holder = document.createElement("div");
            holder.innerHTML = "<script></script>";
            return holder.firstChild;
        }
        try {
            return document.createElement(tag);
        } catch {
            return document.createElement("bn-unnamed");     // a name the DOM refuses: shown, and unequal
        }
    }

    // Controls whose value is their own (HTML's "value" mode); on a checkbox and the like, setting it writes the attribute.
    const DEFAULT_VALUE = new Set(["checkbox", "radio", "hidden", "submit", "button", "reset", "image", "file"]);
    function holdsValue(control) {
        return control.localName === "textarea" || control.localName === "select"
            || control.localName === "input" && !DEFAULT_VALUE.has(control.type);
    }

    function set(element, attribute, value) {
        try {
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
        const made = document.createElementNS(SVG, element.localName);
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
        element.parentNode?.replaceChild(made, element);
        return made;
    }

    // ---- events back to the app ----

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
    }

    // The engine's named keys (MirrorNames.cs); any other key crosses as the character it types.
    const KEYS = new Set(["Tab", "Enter", "Escape", " ", "Backspace", "Delete", "ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown", "Home", "End", "PageUp", "PageDown"]);

    function send(type, event, target) {
        const id = target && ids.get(target);
        if (id === undefined || socket.readyState !== WebSocket.OPEN)
            return;
        const w = new Writer();
        w.bytes.push(0x42, 0x4E, 0x4D, 0x52, VERSION & 0xFF, VERSION >> 8, EVENTS, 0);
        w.uint(applied);
        w.byte(64);
        w.uint(++sent);
        w.uint(id);
        w.string(type);
        w.float(event.clientX ?? 0);
        w.float(event.clientY ?? 0);
        w.int(event.button ?? 0);
        const key = event.key ?? "";
        w.string(KEYS.has(key) ? key : "");
        w.uint([...key].length === 1 ? key.codePointAt(0) : 0);
        w.uint((event.shiftKey ? 1 : 0) | (event.ctrlKey ? 2 : 0) | (event.altKey ? 4 : 0) | (event.metaKey ? 8 : 0));
        w.int(0);
        w.int(0);
        w.byte(0);
        state(w, target);
        socket.send(new Uint8Array(w.bytes));
    }

    // The target's control state as this browser's default action left it, which the app's control takes first.
    function state(w, target) {
        if (target.localName === "input" && (target.type === "checkbox" || target.type === "radio")) {
            w.byte(2);
            w.byte(target.checked ? 1 : 0);
        } else if (target.localName === "select") {
            w.byte(3);
            const option = target.selectedOptions[0];
            w.uint(option ? ids.get(option) ?? 0 : 0);
        } else if (holdsValue(target)) {
            w.byte(1);
            w.string(target.value);
            let start = target.value.length, end = start;
            try {
                start = target.selectionStart ?? start;
                end = target.selectionEnd ?? end;
            } catch {
                // a type without a selection (email, number): the caret at the end
            }
            w.uint(start);
            w.uint(end);
        } else {
            w.byte(0);
            return;
        }
        changedBy.set(target, sent);
    }

    // Links and forms are the app's to follow: the browser's own following is prevented, the click crosses.
    document.addEventListener("click", event => {
        if (event.target instanceof Element && event.target.closest("a[href]"))
            event.preventDefault();
        send("click", event, event.target);
    }, true);
    document.addEventListener("submit", event => event.preventDefault(), true);
    for (const type of ["input", "change"])
        document.addEventListener(type, event => send(type, event, event.target), true);
    for (const type of ["keydown", "keyup"])
        document.addEventListener(type, event => send(type, event, document.activeElement ?? event.target), true);

    // The app's URL on this server: the same path under the app's base; the address bar follows without loading a page.
    function follow(url, base) {
        if (url === null || base === null || !url.startsWith(base))
            return;
        const here = new URL(url.slice(base.length), location.origin + new URL(base).pathname);
        if (here.href !== location.href)
            history.replaceState(history.state, "", here.href);
    }
})();
