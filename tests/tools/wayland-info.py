#!/usr/bin/env python3
# Lists the Wayland compositor's globals with their versions, and each output's geometry, modes (refresh in mHz),
# scale and name: what a window here can bind and the display rates it may be paced at. No wayland-info is installed
# on this machine; this reaches libwayland-client through ctypes.
#
#   tests/tools/wayland-info.py

import ctypes as C

wl = C.CDLL("libwayland-client.so.0")
wl.wl_display_connect.restype = C.c_void_p
wl.wl_display_connect.argtypes = [C.c_char_p]
wl.wl_proxy_marshal_array_flags.restype = C.c_void_p
wl.wl_proxy_marshal_array_flags.argtypes = [C.c_void_p, C.c_uint32, C.c_void_p, C.c_uint32, C.c_uint32, C.c_void_p]
wl.wl_proxy_get_version.argtypes = [C.c_void_p]
wl.wl_proxy_get_version.restype = C.c_uint32
wl.wl_proxy_add_listener.argtypes = [C.c_void_p, C.c_void_p, C.c_void_p]
wl.wl_display_roundtrip.argtypes = [C.c_void_p]


def interface(name):
    return C.addressof(C.c_char.in_dll(wl, name + "_interface"))


def request(proxy, opcode, created, arguments, version=None):
    # union wl_argument: eight bytes each; the library writes a new object's proxy into its argument.
    array = (C.c_int64 * max(1, len(arguments)))(*arguments)
    return wl.wl_proxy_marshal_array_flags(proxy, opcode, created, version or wl.wl_proxy_get_version(proxy), 0, array)


GLOBAL = C.CFUNCTYPE(None, C.c_void_p, C.c_void_p, C.c_uint32, C.c_char_p, C.c_uint32)
REMOVE = C.CFUNCTYPE(None, C.c_void_p, C.c_void_p, C.c_uint32)
GEOMETRY = C.CFUNCTYPE(None, C.c_void_p, C.c_void_p, C.c_int32, C.c_int32, C.c_int32, C.c_int32, C.c_int32, C.c_char_p, C.c_char_p, C.c_int32)
MODE = C.CFUNCTYPE(None, C.c_void_p, C.c_void_p, C.c_uint32, C.c_int32, C.c_int32, C.c_int32)
DONE = C.CFUNCTYPE(None, C.c_void_p, C.c_void_p)
SCALE = C.CFUNCTYPE(None, C.c_void_p, C.c_void_p, C.c_int32)
TEXT = C.CFUNCTYPE(None, C.c_void_p, C.c_void_p, C.c_char_p)


def main():
    display = wl.wl_display_connect(None)
    if not display:
        raise SystemExit("wayland-info: no Wayland display (WAYLAND_DISPLAY)")
    outputs = []

    def on_global(data, registry, name, kind, version):
        print(f"global {name}: {kind.decode()} v{version}")
        if kind == b"wl_output":
            outputs.append((name, version))

    keep = [GLOBAL(on_global), REMOVE(lambda *a: None)]
    registry = request(display, 1, interface("wl_registry"), [0])
    listener = (C.c_void_p * 2)(*[C.cast(f, C.c_void_p) for f in keep])
    wl.wl_proxy_add_listener(registry, listener, None)
    wl.wl_display_roundtrip(display)
    for name, version in outputs:
        bound = min(version, 4)
        kind = C.c_char_p(b"wl_output")
        output = request(registry, 0, interface("wl_output"), [name, C.cast(kind, C.c_void_p).value, bound, 0], bound)
        functions = [
            GEOMETRY(lambda d, p, x, y, w, h, sub, make, model, t: print(f"  at {x},{y}, {w}x{h} mm, {make.decode()} {model.decode()}")),
            MODE(lambda d, p, flags, w, h, refresh: print(f"  mode {w}x{h} at {refresh} mHz{' (current)' if flags & 1 else ''}")),
            DONE(lambda d, p: None),
            SCALE(lambda d, p, s: print(f"  scale {s}")),
            TEXT(lambda d, p, s: print(f"  name {s.decode()}")),
            TEXT(lambda d, p, s: print(f"  description {s.decode()}")),
        ]
        table = (C.c_void_p * len(functions))(*[C.cast(f, C.c_void_p) for f in functions])
        keep += [functions, table, kind]
        wl.wl_proxy_add_listener(output, table, None)
        print(f"output {name}:")
        wl.wl_display_roundtrip(display)


if __name__ == "__main__":
    main()
