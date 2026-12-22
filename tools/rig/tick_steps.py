#!/usr/bin/env python3
# tick_steps.py <video> [w h] : decodes every frame (gst-launch -> raw GRAY8), reads the tick counter drawn by anim.py
# (16 cells at video y=620, x=40+b*40 when the region starts at screen y=100), prints the tick steps
# between consecutive frames and their PTS deltas.
import subprocess, sys, re, collections

path = sys.argv[1]
W, H = int(sys.argv[2]) if len(sys.argv) > 2 else 1280, int(sys.argv[3]) if len(sys.argv) > 3 else 720
dec = "decodebin ! videoconvert ! video/x-raw,format=GRAY8"
raw = subprocess.run(["gst-launch-1.0", "-q", "filesrc", f"location={path}", "!", *dec.split(), "!",
                      "fdsink", "fd=1"], capture_output=True).stdout
fs = W * H
n = len(raw) // fs
ticks = []
for i in range(n):
    f = raw[i * fs:(i + 1) * fs]
    v = 0
    for b in range(16):
        if f[620 * W + 40 + b * 40] > 128:
            v |= 1 << b
    ticks.append(v)
pts = []
out = subprocess.run(["gst-launch-1.0", "-v", "filesrc", f"location={path}", "!", "qtdemux", "!", "fakesink",
                      "silent=false", "sync=false"], capture_output=True, text=True).stdout
for m in re.finditer(r"chain .*?pts: (\d+):(\d+):(\d+)\.(\d+)", out):
    h, mi, s, frac = m.groups()
    pts.append((int(h) * 3600 + int(mi) * 60 + int(s)) * 1000 + int(frac) / 1e6)
pts.sort()
steps = [ticks[i + 1] - ticks[i] for i in range(n - 1)]
c = collections.Counter(steps)
print(f"frames {n}, tick steps histogram {sorted(c.items())}")
if pts:
    d = [round(pts[i + 1] - pts[i], 1) for i in range(len(pts) - 1)]
    print(f"pts frames {len(pts)}, delta histogram {sorted(collections.Counter(d).items())[:20]}")
print("first 60 steps:", steps[:60])
