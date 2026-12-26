#!/usr/bin/env python3
# motion_steps.py <video> [w h]: how evenly the bar of tick_anim.py moves, also in blended frames (which
# the tick counter of tick_steps.py cannot read). Needs numpy. Per frame it takes the light-weighted
# centre of the bar (row at video y=300), then prints the frame rate and the spread of the bar's speed
# between frames: 0% = perfectly even. A .gif needs Pillow.
import re, subprocess, sys
import numpy as np

path = sys.argv[1]
W, H = (int(sys.argv[2]), int(sys.argv[3])) if len(sys.argv) > 3 else (1280, 720)
if path.endswith(".gif"):
    from PIL import Image, ImageSequence
    gif, rows, pts, ends, t = Image.open(path), [], [], [], 0.0
    for f in ImageSequence.Iterator(gif):
        rows.append(np.asarray(f.convert("L"))[300].astype(float))
        pts.append(t)
        t += f.info["duration"] / 1000
        ends.append(t)
    rows = np.array(rows)
    W = rows.shape[1]
else:
    raw = subprocess.run(["gst-launch-1.0", "-q", "filesrc", f"location={path}", "!", "decodebin", "!", "videoconvert", "!",
                          "video/x-raw,format=GRAY8", "!", "fdsink", "fd=1"], capture_output=True).stdout
    rows = np.frombuffer(raw, np.uint8)[: len(raw) // (W * H) * W * H].reshape(-1, H, W)[:, 300, :].astype(float)
light = np.where(rows < 20, 0, rows / 255) ** 2.2
if not path.endswith(".gif"):
    out = subprocess.run(["gst-launch-1.0", "-v", "filesrc", f"location={path}", "!", "qtdemux", "!", "fakesink",
                          "silent=false", "sync=false"], capture_output=True, text=True).stdout
    pts = sorted((int(h) * 60 + int(m)) * 60 + float(s) for h, m, s in re.findall(r"chain .*?pts: (\d+):(\d+):([\d.]+)", out))
n = min(len(pts), len(rows))
x = np.arange(W)
inside = [(light[i, :8].sum() + light[i, -8:].sum()) == 0 and light[i].sum() > 5 for i in range(n)]
centre = [float((light[i] * x).sum() / light[i].sum()) if inside[i] else 0.0 for i in range(n)]
# A GIF frame shows for 2, 3 or 4 whole centiseconds: judge where the bar is at the middle of that.
middle = [(a + b) / 2 for a, b in zip(pts, ends)] if path.endswith(".gif") else pts
speed, gaps = [], []
for i in range(n - 1):
    gaps.append(pts[i + 1] - pts[i])
    if inside[i] and inside[i + 1] and centre[i + 1] > centre[i]:
        speed.append((centre[i + 1] - centre[i]) / (middle[i + 1] - middle[i]))
speed, gaps = np.array(speed), np.array(gaps) * 1000
print(f"{n} frames, {1000 / gaps.mean():.2f} fps, gap min/median/max {gaps.min():.1f}/{np.median(gaps):.1f}/{gaps.max():.1f} ms")
print(f"bar speed {speed.mean():.0f} px/s, spread {100 * speed.std() / speed.mean():.1f}%, "
      f"worst {100 * abs(speed / speed.mean() - 1).max():.0f}% off, {len(speed)} steps")
