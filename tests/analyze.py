"""Measures A/V offset, frame pacing and colours of clips made by `EncoreTests capture`.
usage: analyze.py <engine dir with ffmpeg/ffprobe> <clip.mp4> <display w> <display h>"""
import subprocess, sys, json, numpy as np
eng, clip, dw, dh = sys.argv[1], sys.argv[2], int(sys.argv[3]), int(sys.argv[4])
run = lambda *a: subprocess.run(a, capture_output=True, check=True).stdout
info = json.loads(run(eng + "/ffprobe.exe", "-v", "error", "-show_streams", "-show_format", "-of", "json", clip))
v = next(s for s in info["streams"] if s["codec_type"] == "video"); W, H = v["width"], v["height"]
print("streams:", [(s["codec_name"], s.get("tags", {}).get("title") or s.get("tags", {}).get("handler_name")) for s in info["streams"]])
print(f"{W}x{H} dur {float(info['format']['duration']):.2f}s {int(info['format']['bit_rate'])/1e6:.1f} Mbps  {v.get('pix_fmt')} {v.get('color_space')} {v.get('color_range')} start v={v['start_time']}")
pts = np.array([float(x.split(",")[0]) for x in run(eng + "/ffprobe.exe", "-v", "error", "-select_streams", "v", "-show_entries", "packet=pts_time", "-of", "csv=p=0", clip).decode().split() if x[0] != "N"])
d = np.diff(np.sort(pts)) * 1000
print(f"frames {len(pts)}  avg fps {(len(pts)-1)/(pts.max()-pts.min()):.2f}  interval ms: median {np.median(d):.1f} p1 {np.percentile(d,1):.1f} p99 {np.percentile(d,99):.1f} max {d.max():.1f}")
k = W / dw
def crop(x, y, w, h):  # region of the test window, in display pixels
    f = f"crop={int(w*k)//2*2}:{int(h*k)//2*2}:{int(x*k)//2*2}:{int(y*k)//2*2},scale=1:1:flags=area,format=rgb24"
    return np.frombuffer(run(eng + "/ffmpeg.exe", "-v", "error", "-i", clip, "-map", "0:v:0", "-fps_mode", "passthrough", "-vf", f, "-f", "rawvideo", "-"), np.uint8).reshape(-1, 3)
lum = crop(110, 110, 200, 80).mean(1); s = np.sort(pts)[:len(lum)]
on = s[1:][(lum[1:len(s)] > 128) & (lum[:len(s)-1] <= 128)]
ai = 1 if len(info["streams"]) > 2 else 0
raw = np.frombuffer(run(eng + "/ffmpeg.exe", "-v", "error", "-i", clip, "-map", f"0:a:{ai}", "-ac", "1", "-ar", "48000", "-f", "s16le", "-"), np.int16).astype(float)
t = np.arange(len(raw)) / 48000; z = raw * np.exp(-2j * np.pi * 1000 * t); m = np.abs(np.convolve(z, np.ones(480) / 480, "same")); env = m > 0.5 * np.percentile(m, 97); idx = np.flatnonzero(env[1:] & ~env[:-1]) / 48000
ons = [t for i, t in enumerate(idx) if i == 0 or t - idx[i - 1] > 0.3]
off = [(min(ons, key=lambda t: abs(t - f)) - f) * 1000 for f in on] if ons else []
print(f"flashes {len(on)} beeps {len(ons)}  sound minus picture ms: {np.round(off,0)}")
for name, x, want in (("red", 90, (200, 40, 60)), ("green", 230, (40, 180, 90)), ("blue", 370, (50, 90, 220))):
    print(f"{name}: want {want} got {tuple(int(c) for c in np.median(crop(x, 290, 60, 40), 0))}")
