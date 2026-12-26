#!/usr/bin/env python3
# Test animation for recording smoothness: a white bar moving STEP px per frame-clock tick on black,
# plus a binary tick counter row (16 cells at y=700) so a decoder can read which tick each frame shows.
# tick_anim.py [fps]: with fps the picture advances that often instead (a game slower than the monitor).
import sys
import gi
gi.require_version("Gtk", "4.0")
gi.require_version("Graphene", "1.0")
gi.require_version("Gdk", "4.0")
from gi.repository import Gtk, Gdk, Graphene

STEP = 8
FPS = float(sys.argv[1]) if len(sys.argv) > 1 else 0
BLACK = Gdk.RGBA(); BLACK.parse("black")
WHITE = Gdk.RGBA(); WHITE.parse("white")

def rect(x, y, w, h):
    r = Graphene.Rect(); r.init(x, y, w, h); return r

class Anim(Gtk.Widget):
    def __init__(self):
        super().__init__()
        self.n = 0
        self.set_hexpand(True); self.set_vexpand(True)
        self.add_tick_callback(self.tick)

    def tick(self, widget, clock):
        n = int(clock.get_frame_time() * FPS / 1e6) if FPS else self.n + 1
        if n != self.n:
            self.n = n
            self.queue_draw()
        return True

    def do_snapshot(self, snap):
        w, h = self.get_width(), self.get_height()
        snap.append_color(BLACK, rect(0, 0, w, h))
        x = (self.n * STEP) % max(1, w - 40)
        snap.append_color(WHITE, rect(x, 200, 40, 400))
        # Still greys and colours: a blended recording must show them exactly like an unblended one.
        for i in range(32):
            c = Gdk.RGBA(); c.red = c.green = c.blue = i / 31
            snap.append_color(c, rect(20 + i * 20, 640, 20, 40))
        for i, name in enumerate(("red", "lime", "blue", "#c86428")):
            c = Gdk.RGBA(); c.parse(name)
            snap.append_color(c, rect(700 + i * 40, 640, 40, 40))
        for b in range(16):
            if (self.n >> b) & 1:
                snap.append_color(WHITE, rect(20 + b * 40, 700, 40, 40))

def on_activate(app):
    win = Gtk.ApplicationWindow(application=app)
    win.set_default_size(1920, 1080)
    win.set_child(Anim())
    win.fullscreen()
    win.present()

app = Gtk.Application(application_id="net.roelite.rectest")
app.connect("activate", on_activate)
app.run([])
