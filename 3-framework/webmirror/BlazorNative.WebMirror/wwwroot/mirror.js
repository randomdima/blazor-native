// Blazor Native's web mirror, the viewer's side (Web-Mirror-Plan.md WM1). Runs only in a viewer's browser, as
// blazor.web.js does for Blazor Server; the native app runs no script. It reads the app's batches in the mirror's
// encoding (MirrorEncoding.cs) from a WebSocket and applies them to this document: the tree, attributes, text, the head,
// and the app's URL by history.replaceState. Read-only: it sends nothing (input is WM3's).
(() => {
    "use strict";

    const OLDEST = 1, NEWEST = 3;                               // the encoding versions read, as MirrorEncoding's
    const BATCH = 1, CLOSE = 4;
    const SVG = "http://www.w3.org/2000/svg", HTML = "http://www.w3.org/1999/xhtml";
    const DOCUMENT = 1;

    // A page framed in itself would mirror the app again inside the frame: nested documents are WM5's.
    if (window.top !== window)
        return;

    const nodes = new Map();                                    // the app's node ids to this document's nodes
    const ids = new WeakMap();
    const names = [];                                           // the connection's names, by index
    const utf8 = new TextDecoder("utf-8");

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
                case 10: { const control = node(reader.uint()), value = reader.string() ?? ""; if (holdsValue(control)) control.value = value; break; }
                case 11: node(reader.uint()).checked = true; break;
                case 12: node(reader.uint()).checked = false; break;
                case 13: reader.uint(); reader.uint(); reader.uint(); break;           // a selection: WM2's
                case 14: { reader.uint(); const option = reader.uint(); if (option !== 0) node(option).selected = true; break; }
                case 15: nodes.delete(reader.uint()); break;
                case 32: reader.uint(); break;                                          // an acknowledgement: for events, WM3's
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

    // The app's URL on this server: the same path under the app's base; the address bar follows without loading a page.
    function follow(url, base) {
        if (url === null || base === null || !url.startsWith(base))
            return;
        const here = new URL(url.slice(base.length), location.origin + new URL(base).pathname);
        if (here.href !== location.href)
            history.replaceState(history.state, "", here.href);
    }
})();
