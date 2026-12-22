"""D-Bus helpers for the isolated GNOME rig (tools/roesnip/isolated_gnome.sh).

Run only through `isolated_gnome.sh run`, so DBUS_SESSION_BUS_ADDRESS is the rig's private
bus and every call reaches the rig's own mutter, never the desktop's.

  monitors                      connector, x, y, w, h, refresh per logical monitor
  screenshot <png>              every monitor via mutter ScreenCast, stitched by layout
  keys <keysym>...              press+release each keysym (X11 keysym names, e.g. Return Tab)
  click <x> <y> [button]        pointer to x,y (layout coordinates, primary monitor) + click (1 left, 2 right)
  move <x> <y>                  pointer move only
  scroll <x> <y> <notches>      pointer to x,y, then wheel notches (positive = down)
  wiggle <secs> [hz]            keep the pointer moving (40 px swing) on its current monitor
  consent                       answer the open Share Screen dialog (1-2 monitors): all monitors, Share

A mutter RemoteDesktop/ScreenCast session dies with the D-Bus connection that made it, so
each command keeps one connection for its whole life.
"""
import os
import subprocess
import sys
import tempfile
import time

import gi

gi.require_version("Gio", "2.0")
from gi.repository import Gio, GLib  # noqa: E402

BUS = Gio.bus_get_sync(Gio.BusType.SESSION, None)
MUTTER = "org.gnome.Mutter"


def call(name, path, iface, method, args=None, reply=None):
    return BUS.call_sync(name, path, iface, method, args, GLib.VariantType(reply) if reply else None,
                         Gio.DBusCallFlags.NONE, 10000, None)


def monitors():
    st = call(MUTTER + ".DisplayConfig", "/org/gnome/Mutter/DisplayConfig", MUTTER + ".DisplayConfig",
              "GetCurrentState", None, "(ua((ssss)a(siiddada{sv})a{sv})a(iiduba(ssss)a{sv})a{sv})").unpack()
    _serial, mons, logical, _props = st
    sizes = {}
    for (conn, _v, _p, _s), modes, _mp in mons:
        for mode in modes:
            if mode[6].get("is-current"):
                sizes[conn] = (mode[1], mode[2], mode[3])
    out = []
    for x, y, scale, _t, _prim, lmons, _lp in logical:
        for conn, *_rest in lmons:
            w, h, hz = sizes.get(conn, (0, 0, 0.0))
            out.append((conn, x, y, int(round(w / scale)), int(round(h / scale)), hz))
    return out


class Wait:
    def __init__(self):
        self.loop = GLib.MainLoop()
        self.value = None

    def run(self, timeout_s):
        GLib.timeout_add(int(timeout_s * 1000), self.loop.quit)
        self.loop.run()
        return self.value


def start_cast(connectors):
    """Returns (session path, [(connector, stream path)], {stream path: node id}, Wait)."""
    session = call(MUTTER + ".ScreenCast", "/org/gnome/Mutter/ScreenCast", MUTTER + ".ScreenCast",
                   "CreateSession", GLib.Variant("(a{sv})", ({},)), "(o)").unpack()[0]
    streams = []
    nodes = {}
    wait = Wait()

    def on_signal(_c, _s, path, _i, _n, params, _u):
        nodes[path] = params.unpack()[0]
        if len(nodes) == len(streams):
            wait.loop.quit()

    BUS.signal_subscribe(None, MUTTER + ".ScreenCast.Stream", "PipeWireStreamAdded", None, None,
                         Gio.DBusSignalFlags.NONE, on_signal, None)
    for conn in connectors:
        sp = call(MUTTER + ".ScreenCast", session, MUTTER + ".ScreenCast.Session", "RecordMonitor",
                  GLib.Variant("(sa{sv})", (conn, {"cursor-mode": GLib.Variant("u", 1)})), "(o)").unpack()[0]
        streams.append((conn, sp))
    call(MUTTER + ".ScreenCast", session, MUTTER + ".ScreenCast.Session", "Start")
    return session, streams, nodes, wait


def screenshot(png):
    mons = monitors()
    session, streams, nodes, wait = start_cast([m[0] for m in mons])
    wait.run(5)
    tmp = tempfile.mkdtemp(prefix="rigshot.")
    parts = []
    for (conn, sp), mon in zip(streams, mons):
        node = nodes.get(sp)
        if node is None:
            sys.exit("no PipeWire node for " + conn)
        out = os.path.join(tmp, conn + ".png")
        # Damage-driven stream: the first buffer comes from the start-of-stream paint.
        r = subprocess.run(["timeout", "8", "gst-launch-1.0", "-q", "pipewiresrc", "path=%d" % node,
                            "num-buffers=1", "!", "videoconvert", "!", "pngenc", "!", "filesink",
                            "location=" + out], capture_output=True, text=True)
        if r.returncode != 0 or not os.path.exists(out):
            sys.exit("capture of %s failed: %s" % (conn, (r.stderr or "").strip()[:300]))
        parts.append((mon, out))
    call(MUTTER + ".ScreenCast", session, MUTTER + ".ScreenCast.Session", "Stop")
    from PIL import Image
    minx = min(m[1] for m, _ in parts)
    miny = min(m[2] for m, _ in parts)
    maxx = max(m[1] + m[3] for m, _ in parts)
    maxy = max(m[2] + m[4] for m, _ in parts)
    canvas = Image.new("RGB", (maxx - minx, maxy - miny))
    for m, path in parts:
        im = Image.open(path).convert("RGB")
        if im.size != (m[3], m[4]):
            im = im.resize((m[3], m[4]))
        canvas.paste(im, (m[1] - minx, m[2] - miny))
    canvas.save(png)
    for _m, path in parts:
        os.remove(path)
    os.rmdir(tmp)
    print(png, canvas.size, " ".join("%s@%d,%d" % (m[0], m[1], m[2]) for m, _ in parts))


def remote_desktop():
    rd = call(MUTTER + ".RemoteDesktop", "/org/gnome/Mutter/RemoteDesktop", MUTTER + ".RemoteDesktop",
              "CreateSession", None, "(o)").unpack()[0]
    call(MUTTER + ".RemoteDesktop", rd, MUTTER + ".RemoteDesktop.Session", "Start")
    return rd, []


def rd_call(rd, method, sig, *args):
    call(MUTTER + ".RemoteDesktop", rd, MUTTER + ".RemoteDesktop.Session", method, GLib.Variant(sig, args))


def keys(names):
    rd, _ = remote_desktop()
    for name in names:
        keysym = keysym_of(name)
        rd_call(rd, "NotifyKeyboardKeysym", "(ub)", keysym, True)
        rd_call(rd, "NotifyKeyboardKeysym", "(ub)", keysym, False)
        time.sleep(0.15)
    call(MUTTER + ".RemoteDesktop", rd, MUTTER + ".RemoteDesktop.Session", "Stop")


def keysym_of(name):
    table = {"Return": 0xff0d, "Tab": 0xff09, "Escape": 0xff1b, "space": 0x20, "Left": 0xff51,
             "Up": 0xff52, "Right": 0xff53, "Down": 0xff54, "Print": 0xff61, "Shift_L": 0xffe1,
             "Super_L": 0xffeb, "BackSpace": 0xff08}
    if name in table:
        return table[name]
    if len(name) == 1:
        return ord(name)
    if name.startswith("0x"):
        return int(name, 16)
    sys.exit("unknown keysym " + name)


def pointer(x, y, button, scroll=0):
    # Relative motion only (absolute motion needs a negotiated stream and still missed). Mutter
    # clamps a move that ends off every monitor to the current one, and in the headless shell the
    # virtual pointer did not cross into a second monitor: so walk to 0,0 (the rig turns hot
    # corners off) and then to the target, in steps. Virtual pointer motion is not accelerated.
    mons = monitors()
    if not any(m[1] <= x < m[1] + m[3] and m[2] <= y < m[2] + m[4] for m in mons):
        sys.exit("point %d,%d is on no monitor" % (x, y))
    step = max(100, min(min(m[3], m[4]) for m in mons) // 2)
    rd, _ = remote_desktop()

    def walk(dx, dy):
        n = max(1, int(max(abs(dx), abs(dy)) // step) + 1)
        for _ in range(n):
            rd_call(rd, "NotifyPointerMotionRelative", "(dd)", dx / n, dy / n)
            time.sleep(0.01)

    walk(-20000, 0)
    walk(0, -20000)
    walk(x, 0)
    walk(0, y)
    time.sleep(0.2)
    if button:
        rd_call(rd, "NotifyPointerButton", "(ib)", button, True)
        time.sleep(0.08)
        rd_call(rd, "NotifyPointerButton", "(ib)", button, False)
        time.sleep(0.2)
    for _ in range(abs(scroll)):
        # Vertical axis 0, one wheel notch per call; positive scrolls down.
        rd_call(rd, "NotifyPointerAxisDiscrete", "(ui)", 0, 1 if scroll > 0 else -1)
        time.sleep(0.05)
    call(MUTTER + ".RemoteDesktop", rd, MUTTER + ".RemoteDesktop.Session", "Stop")


def wiggle(secs, hz):
    # Pointer moving back and forth (relative, 40 px swing) for secs at hz events per second.
    rd, _ = remote_desktop()
    end = time.monotonic() + secs
    i = 0
    while time.monotonic() < end:
        rd_call(rd, "NotifyPointerMotionRelative", "(dd)", 4.0 if (i // 10) % 2 == 0 else -4.0, 0.0)
        i += 1
        time.sleep(1.0 / hz)
    call(MUTTER + ".RemoteDesktop", rd, MUTTER + ".RemoteDesktop.Session", "Stop")
    print("wiggle: %d motion events" % i)


def consent():
    # xdg-desktop-portal-gnome 50's Share Screen dialog is a fixed size, centred on the primary
    # monitor (the first virtual one); offsets measured from rig screenshots. One monitor comes
    # preselected; with two, both tiles are clicked (single clicks toggle, multi-select).
    mons = monitors()
    p = next((m for m in mons if m[1] == 0 and m[2] == 0), mons[0])
    cx, cy = p[1] + p[3] // 2, p[2] + p[4] // 2
    if len(mons) == 2:
        pointer(cx - 140, cy + 83, 0x110)
        pointer(cx + 139, cy + 83, 0x110)
    elif len(mons) == 3 and [(m[3], m[4]) for m in sorted(mons, key=lambda m: m[1])] == \
            [(2560, 1440), (2560, 1440), (1440, 2560)]:
        # Layout 2560x1440,2560x1440,1440x2560 side by side (the owner's desktop): none preselected.
        pointer(cx - 170, cy + 37, 0x110)
        pointer(cx + 47, cy + 37, 0x110)
        pointer(cx + 217, cy + 83, 0x110)
    elif len(mons) > 2:
        sys.exit("consent: tile offsets known for 1-2 monitors and 2560x1440,2560x1440,1440x2560; screenshot and click the tiles, then Share")
    pointer(cx + 286, cy - 211, 0x110)


def main(argv):
    if not os.environ.get("ROESNIP_RIG"):
        sys.exit("run this through isolated_gnome.sh run (no rig env)")
    cmd = argv[1] if len(argv) > 1 else ""
    if cmd == "monitors":
        for m in monitors():
            print("%s %d %d %d %d %.2f" % m)
    elif cmd == "screenshot" and len(argv) == 3:
        screenshot(argv[2])
    elif cmd == "keys" and len(argv) > 2:
        keys(argv[2:])
    elif cmd == "click" and len(argv) in (4, 5):
        pointer(int(argv[2]), int(argv[3]), 0x110 + (int(argv[4]) - 1 if len(argv) == 5 else 0))
    elif cmd == "wiggle" and len(argv) in (3, 4):
        wiggle(float(argv[2]), float(argv[3]) if len(argv) == 4 else 250.0)
    elif cmd == "consent":
        consent()
    elif cmd == "move" and len(argv) == 4:
        pointer(int(argv[2]), int(argv[3]), 0)
    elif cmd == "scroll" and len(argv) == 5:
        pointer(int(argv[2]), int(argv[3]), 0, int(argv[4]))
    else:
        sys.exit(__doc__)


if __name__ == "__main__":
    main(sys.argv)
