"""Measures A/V offset, frame pacing and colours of clips made by `EncoreTests capture`.
usage: analyze.py <folder with ffmpeg.exe> <clip.mp4> <display w> <display h>"""
import re, subprocess, sys, numpy as np
eng, clip, dw, dh = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4])
ff = lambda *a: subprocess.run([eng + "/ffmpeg.exe", "-hide_banner", *a], capture_output=True)
info = ff("-i", clip).stderr.decode("utf8", "replace"); W, H = map(int, re.search(r"Video: .*?, (\d{3,5})x(\d{3,5})", info).groups()); sounds = len(re.findall(r"Stream #0:\d+.*?: Audio:", info))
print("\n".join(x.strip() for x in info.splitlines() if "Duration" in x or "Stream #" in x))
crc = ff("-v", "error", "-copyts", "-i", clip, "-map", "0:v:0", "-c", "copy", "-f", "framecrc", "-").stdout.decode(); a, b = re.search(r"#tb 0: (\d+)/(\d+)", crc).groups()
pts = np.array([int(x.split(",")[2]) for x in crc.splitlines() if x and x[0] != "#"]) * int(a) / int(b)
d = np.diff(np.sort(pts)) * 1000
print(f"frames {len(pts)}  avg fps {(len(pts)-1)/(pts.max()-pts.min()):.2f}  interval ms: median {np.median(d):.1f} p1 {np.percentile(d,1):.1f} p99 {np.percentile(d,99):.1f} max {d.max():.1f}")
k = W / dw
def crop(x, y, w, h):  # region of the test window, in display pixels
    f = f"crop={int(w*k)//2*2}:{int(h*k)//2*2}:{int(x*k)//2*2}:{int(y*k)//2*2},scale=1:1:flags=area,format=rgb24"
    return np.frombuffer(ff("-v", "error", "-i", clip, "-map", "0:v:0", "-fps_mode", "passthrough", "-vf", f, "-f", "rawvideo", "-").stdout, np.uint8).reshape(-1, 3)
lum = crop(110, 110, 200, 80).mean(1); s = np.sort(pts)[:len(lum)]
on = s[1:][(lum[1:len(s)] > 128) & (lum[:len(s)-1] <= 128)]
ai = 1 if sounds > 1 else 0
raw = np.frombuffer(ff("-v", "error", "-i", clip, "-map", f"0:a:{ai}", "-ac", "1", "-ar", "48000", "-f", "s16le", "-").stdout, np.int16).astype(float)
t = np.arange(len(raw)) / 48000; z = raw * np.exp(-2j * np.pi * 1000 * t); m = np.abs(np.convolve(z, np.ones(480) / 480, "same")); env = m > 0.5 * np.percentile(m, 97); idx = np.flatnonzero(env[1:] & ~env[:-1]) / 48000
ons = [t for i, t in enumerate(idx) if i == 0 or t - idx[i - 1] > 0.3]
off = [(min(ons, key=lambda t: abs(t - f)) - f) * 1000 for f in on] if ons else []
print(f"flashes {len(on)} beeps {len(ons)}  sound minus picture ms: {np.round(off,0)}")
for name, x, want in (("red", 90, (200, 40, 60)), ("green", 230, (40, 180, 90)), ("blue", 370, (50, 90, 220))):
    print(f"{name}: want {want} got {tuple(int(c) for c in np.median(crop(x, 290, 60, 40), 0))}")
