"""5.2: connection sounds ("Cosmic gate") and the "beam" animation (same design as APK 5.6).

Sounds are synthesized in code (no files, Python standard library only):
written once as %APPDATA%\\SamirRemote\\fx\\*.wav and played asynchronously with winsound.
No vibration. On non-Windows systems sound simply isn't played.
"""
import math
import os
import struct
import threading
import time
import tkinter as tk
import wave

from .common import APP_DIR, log_error

OPEN, TICK, CONNECTED, LOST, INCOMING, BYE = "open", "tick", "connected", "lost", "incoming", "bye"

_settings = None            # config.Settings (set when App is built)
_lock = threading.Lock()


def init(settings):
    global _settings
    _settings = settings


def _get(key, default):
    try:
        v = _settings[key] if _settings is not None else None
    except Exception:
        v = None
    return default if v is None else v


def sounds_on():
    return bool(_get("fx_sounds", True))


def anim_on():
    return bool(_get("fx_anim", True))


def volume():
    try:
        return max(0, min(100, int(_get("fx_volume", 70))))
    except (TypeError, ValueError):
        return 70


# ---------------------------------------------------------------- synthesis: "Cosmic gate" (5.2)
# The same algorithm exists in the APK (Fx.java) — the sound is identical on the phone and the computer.
# Connected: metal lock "click" → air "pshhh" → a second click and a light metal chime.
# Lost: air is drawn out → the door shuts with a heavy "thud" → click.
RATE = 44100

DOOR_OPEN = (0.45, [
    ("osc", "sq", 0.00, 1200, 0, 0.001, 0.03, 0.15),
    ("noise", 0.03, 0.55, 0.30, "hp", 6000, 1500),
    ("osc", "sin", 0.03, 180, 320, 0.03, 0.50, 0.15),
    ("osc", "sq", 0.60, 900, 0, 0.001, 0.04, 0.12),
    ("fm", 0.62, 1318.5, 0.60, 0.06, 3.0, 1.0),
])
DOOR_CLOSE = (0.50, [
    ("noise", 0.00, 0.35, 0.25, "hp", 1500, 5000),
    ("osc", "sin", 0.00, 260, 140, 0.03, 0.32, 0.15),
    ("osc", "sin", 0.36, 90, 35, 0.003, 0.60, 0.60),
    ("noise", 0.36, 0.20, 0.35, "lp", 400, 100),
    ("osc", "sq", 0.37, 500, 0, 0.001, 0.04, 0.10),
])
# 5.9: opening sound — "Cosmic gate family": air flow → metal click + chime → two gentle signals → final click
INTRO = (0.50, [
    ("noise", 0.00, 0.90, 0.16, "hp", 800, 4500),
    ("osc", "sq", 0.85, 1100, 0, 0.001, 0.03, 0.08),
    ("fm", 0.90, 1318.5, 0.90, 0.05, 3.0, 1.0),
    ("fm", 1.55, 1568.0, 0.35, 0.035, 3.0, 1.0),
    ("fm", 2.45, 1175.0, 0.35, 0.035, 3.0, 1.0),
    ("osc", "sq", 3.15, 900, 0, 0.001, 0.03, 0.06),
])
TAIL = 1.3                     # extra time for the reverb


def _env(i, a, d, v):
    """Like WebAudio: 0.0001 → v (a s), then v → 0.0001 (d s), exponential."""
    t = i / RATE
    if t < a:
        return 0.0001 * (v / 0.0001) ** (t / a)
    t -= a
    if t < d:
        return v * (0.0001 / v) ** (t / d)
    return 0.0


def _ramp(f1, f2, t, dur):
    return f1 * (f2 / f1) ** min(1.0, t / dur) if f2 else f1


class _Rng:                    # deterministic noise (same numbers as Java)
    def __init__(self):
        self.x = 2463534242

    def next(self):
        x = self.x
        x ^= (x << 13) & 0xFFFFFFFF
        x ^= x >> 17
        x ^= (x << 5) & 0xFFFFFFFF
        self.x = x
        return x / 2147483648.0 - 1.0


def _biquad(kind, fc, q=0.7071):
    w = 2 * math.pi * min(fc, RATE * 0.45) / RATE
    cs, al = math.cos(w), math.sin(w) / (2 * q)
    if kind == "lp":
        b0 = b2 = (1 - cs) / 2
        b1 = 1 - cs
    else:
        b0 = b2 = (1 + cs) / 2
        b1 = -(1 + cs)
    a0 = 1 + al
    return b0 / a0, b1 / a0, b2 / a0, (-2 * cs) / a0, (1 - al) / a0


def _render(spec):
    send, events = spec
    n = int(RATE * (max(e[2] if e[0] == "osc" else e[1] for e in events) + 1.0 + TAIL))
    dry = [0.0] * n
    rng = _Rng()
    for e in events:
        if e[0] == "osc":
            _, typ, t0, f1, f2, a, d, v = e
            s0, m = int(t0 * RATE), int((a + d) * RATE)
            ph = 0.0
            for i in range(m):
                if s0 + i >= n:
                    break
                ph += 2 * math.pi * _ramp(f1, f2, i / RATE, a + d) / RATE
                w = math.sin(ph)
                if typ == "sq":
                    w = 1.0 if w >= 0 else -1.0
                dry[s0 + i] += w * _env(i, a, d, v)
        elif e[0] == "noise":
            _, t0, dur, v, kind, f1, f2 = e
            s0, m = int(t0 * RATE), int(dur * RATE)
            x1 = x2 = y1 = y2 = 0.0
            co = None
            for i in range(m):
                if s0 + i >= n:
                    break
                if i % 32 == 0:
                    co = _biquad(kind, _ramp(f1, f2, i / RATE, dur))
                b0, b1, b2, a1, a2 = co
                x = rng.next()
                y = b0 * x + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2
                x2, x1, y2, y1 = x1, x, y1, y
                dry[s0 + i] += y * _env(i, dur * 0.4, dur * 0.6, v)
        else:                  # fm chime
            _, t0, f, d, v, ratio, idx = e
            s0, m = int(t0 * RATE), int((0.004 + d) * RATE)
            pc = pm = 0.0
            for i in range(m):
                if s0 + i >= n:
                    break
                t = i / RATE
                depth = f * idx * (1.0 / (f * idx)) ** min(1.0, t / d)
                pm += 2 * math.pi * f * ratio / RATE
                pc += 2 * math.pi * (f + depth * math.sin(pm)) / RATE
                dry[s0 + i] += math.sin(pc) * _env(i, 0.004, d, v)
    # Schroeder reverb: 4 combs + 2 allpasses
    wet = [0.0] * n
    for dl, fb in ((1557, 0.80), (1617, 0.79), (1491, 0.78), (1422, 0.77)):
        buf = [0.0] * dl
        k = 0
        lp = 0.0
        for i in range(n):
            out = buf[k]
            lp = out * 0.75 + lp * 0.25
            buf[k] = dry[i] + lp * fb
            k = k + 1 if k + 1 < dl else 0
            wet[i] += out * 0.25
    for dl in (225, 556):
        buf = [0.0] * dl
        k = 0
        for i in range(n):
            bo = buf[k]
            x = wet[i]
            y = -0.5 * x + bo
            buf[k] = x + 0.5 * y
            k = k + 1 if k + 1 < dl else 0
            wet[i] = y
    mix = [dry[i] + wet[i] * send * 0.9 for i in range(n)]
    while len(mix) > 1 and abs(mix[-1]) < 1e-4:          # trim trailing silence
        mix.pop()
    return mix


def _samples(kind):
    if kind == OPEN:
        mix, target = _render(INTRO), 0.6          # the opening is quieter
    else:
        mix, target = _render(DOOR_CLOSE if kind in (LOST, BYE) else DOOR_OPEN), 0.85
    peak = max(abs(v) for v in mix) or 1.0
    return [v * target / peak for v in mix]


def wav_bytes(kind, vol=100):
    k = vol / 100.0
    data = b"".join(struct.pack("<h", int(max(-1.0, min(1.0, v * k)) * 32767)) for v in _samples(kind))
    import io
    bio = io.BytesIO()
    with wave.open(bio, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes(data)
    return bio.getvalue()


def _wav_path(kind, vol):
    d = os.path.join(APP_DIR, "fx")
    name = "intro" if kind == OPEN else ("door_close" if kind in (LOST, BYE) else "door_open")
    p = os.path.join(d, f"{name}_{vol}.wav")
    if not os.path.exists(p):
        os.makedirs(d, exist_ok=True)
        tmp = p + ".tmp"
        with open(tmp, "wb") as f:
            f.write(wav_bytes(kind, vol))
        os.replace(tmp, p)
    return p


def play(kind, force=False):
    """Plays the sound in the background; never throws. force — regardless of the setting (for testing)."""
    if not force and not sounds_on():
        return
    vol = volume()
    if vol <= 0:
        return
    if kind == TICK:                     # no sound while "connecting" (5.9: there is an opening sound)
        return
    vol = int(round(vol / 10.0) * 10) or 10        # 10 steps — at most 10 files per sound on disk
    threading.Thread(target=_play_now, args=(kind, vol), daemon=True, name="fx").start()


def _play_now(kind, vol):
    try:
        import winsound
    except ImportError:
        return
    try:
        with _lock:
            path = _wav_path(kind, vol)
        winsound.PlaySound(path, winsound.SND_FILENAME | winsound.SND_ASYNC | winsound.SND_NODEFAULT)
    except Exception as ex:
        log_error(f"fx sound: {ex!r}")


# ---------------------------------------------------------------- beam animation
IDLE, A_OPEN, A_CONNECTING, A_CONNECTED, A_LOST, A_RETRY, A_LINK = range(7)

GREEN = "#2BD67A"
GREEN_DIM = "#1f6b45"
GREEN_BG = "#06281a"           # 5.4: dark green backdrop during the connect transition
ORANGE = "#fb8c00"
RED = "#ff4d4d"                # 5.4: disconnected
RED_BG = "#1c0606"
RED_GLOW = "#4a1010"
WHITE = "#ffffff"
GRAY = "#8a8a8a"
LINK_SECS = 1.5                # 5.4: length of the connect transition
_DUR = {A_OPEN: 1.5, A_CONNECTED: 0.9, A_LOST: 0.8, A_LINK: LINK_SECS}


def _mix(c1, c2, k):
    """Color fade from c1 to c2 (Tk has no transparency — fades toward the background)."""
    a = [int(c1[i:i + 2], 16) for i in (1, 3, 5)]
    b = [int(c2[i:i + 2], 16) for i in (1, 3, 5)]
    k = max(0.0, min(1.0, k))
    return "#%02x%02x%02x" % tuple(int(a[i] + (b[i] - a[i]) * k) for i in range(3))


def _ease(x):
    x = max(0.0, min(1.0, x))
    return 1 - (1 - x) ** 3


def _overshoot(x):
    c1 = 1.4
    return 1 + (c1 + 1) * (x - 1) ** 3 + c1 * (x - 1) ** 2


def _back(x):
    """Motion that overshoots the target a little and comes back (0→1)."""
    x = max(0.0, min(1.0, x))
    c1 = 1.70158
    c3 = c1 + 1
    return 1 + c3 * (x - 1) ** 3 + c1 * (x - 1) ** 2


class Beam:
    """Draws a beam between two devices on an existing Canvas (with its own tag; doesn't touch other items).
    box=(x, y, w, h) — area to draw in. bg — background color (for fading).
    left/right — "phone" or "pc": THIS device on the left, the remote on the right; the beam always goes left to right.
    backdrop — (x0, y0, x1, y1): during A_LINK this area is covered with dark green."""

    def __init__(self, canvas, box, bg="#000000", tag="beamfx", left="phone", right="pc"):
        self.c = canvas
        self.box = box
        self.bg = bg
        self.tag = tag
        self.left = left
        self.right = right
        self.backdrop = None
        self.mode = IDLE
        self.t0 = 0.0
        self.done = None
        self.job = None

    def set_box(self, box):
        self.box = box

    def set_devices(self, left, right):
        self.left, self.right = left, right

    def play(self, mode, done=None, ticks=True):
        self.mode = mode
        self.done = done
        self.t0 = time.time()
        if not anim_on() and mode in _DUR:
            self._draw(_DUR[mode] + 0.01)
            self._finish()
            return
        if self.job is None:
            self._loop()

    def stop(self):
        self.mode = IDLE
        self.done = None
        if self.job is not None:
            try:
                self.c.after_cancel(self.job)
            except tk.TclError:
                pass
            self.job = None
        try:
            self.c.delete(self.tag)
        except tk.TclError:
            pass

    def _finish(self):
        d, self.done = self.done, None
        if d:
            try:
                d()
            except Exception as ex:
                log_error(f"fx done: {ex!r}")

    def _loop(self):
        self.job = None
        if self.mode == IDLE:
            return
        t = time.time() - self.t0
        try:
            self._draw(t)
        except tk.TclError:
            return                                    # the window was closed
        dur = _DUR.get(self.mode)
        if dur is not None and t >= dur:
            self._finish()
            return                                    # stays on the last frame
        if not anim_on():
            return
        try:
            self.job = self.c.after(16, self._loop)
        except tk.TclError:
            self.job = None

    def _ring(self, cx, cy, q, rmax, col, w, bg=None, rmin=5):
        if 0 <= q <= 1:
            r = rmin + (rmax - rmin) * _ease(q)
            self.c.create_oval(cx - r, cy - r, cx + r, cy + r, outline=_mix(col, bg or self.bg, q), width=w,
                               tags=self.tag)

    def _device(self, kind, x, y, s, col, k=1.0):
        if kind == "phone":
            bw, bh = s * 0.5 * k, s * 0.86 * k
            self.c.create_rectangle(x - bw / 2, y - bh / 2, x + bw / 2, y + bh / 2, outline=col, width=2,
                                    tags=self.tag)
            self.c.create_line(x - bw * 0.18, y + bh * 0.36, x + bw * 0.18, y + bh * 0.36, fill=col, width=2,
                               tags=self.tag)
        else:
            bw, bh = s * 0.92 * k, s * 0.62 * k
            top, bot = y - bh / 2 - s * 0.08, y + bh / 2 - s * 0.08
            self.c.create_rectangle(x - bw / 2, top, x + bw / 2, bot, outline=col, width=2, tags=self.tag)
            self.c.create_line(x, bot, x, bot + s * 0.14 * k, fill=col, width=2, tags=self.tag)
            self.c.create_line(x - bw * 0.22, bot + s * 0.16 * k, x + bw * 0.22, bot + s * 0.16 * k, fill=col,
                               width=2, tags=self.tag)

    def set_fault(self, fault):
        """5.5: whose side is the problem on — "left" (this device), "right" (the remote), None (not known yet).
        Faulty side red, healthy side green; if this device has no internet the remote is gray (unknown)."""
        self.fault = fault
        if self.job is None and self.mode in (A_LOST, A_RETRY):
            try:
                self._draw(5.0)
            except tk.TclError:
                pass

    def _fault_colors(self):
        f = getattr(self, "fault", None)
        if f == "left":
            return RED, GRAY
        if f == "right":
            return GREEN, RED
        return _mix(RED, WHITE, 0.35), RED

    def _cross(self, x, y, r, col):
        if r <= 0.5:
            return
        self.c.create_oval(x - r * 1.9, y - r * 1.9, x + r * 1.9, y + r * 1.9, fill=self.bg if not self.backdrop
                           else RED_BG, outline=col, width=2, tags=self.tag)
        self.c.create_line(x - r, y - r, x + r, y + r, fill=col, width=3, capstyle="round", tags=self.tag)
        self.c.create_line(x - r, y + r, x + r, y - r, fill=col, width=3, capstyle="round", tags=self.tag)

    def _glow_line(self, x1, y, x2, col, bg):
        """Glowing line: wide faint layers below, a bright core on top."""
        for w, k in ((11, 0.82), (7, 0.62), (4, 0.3)):
            self.c.create_line(x1, y, x2, y, fill=_mix(col, bg, k), width=w, capstyle="round", tags=self.tag)
        self.c.create_line(x1, y, x2, y, fill=_mix(col, WHITE, 0.25), width=2, capstyle="round", tags=self.tag)

    def _draw(self, t):
        c = self.c
        c.delete(self.tag)
        x0, y0, w, h = self.box
        if w <= 0 or h <= 0:
            return
        bg = self.bg
        if self.backdrop and self.mode in (A_LINK, A_LOST, A_RETRY):
            # 5.4: full backdrop — dark green on connect (1.5 s, then fades), dark red on disconnect (stays)
            link = self.mode == A_LINK
            base, glow_c = (GREEN_BG, _mix(GREEN_BG, GREEN, 0.22)) if link else (RED_BG, RED_GLOW)
            fade_in = min(1.0, t / (0.25 if link else 0.3)) if self.mode != A_RETRY else 1.0
            fade_out = 0.0
            if link and t >= LINK_SECS - 0.3:
                fade_out = min(1.0, (t - (LINK_SECS - 0.3)) / 0.3)
            col = _mix(self.bg, base, fade_in * (1 - fade_out))
            bx0, by0, bx1, by1 = self.backdrop
            c.create_rectangle(bx0, by0, bx1, by1, fill=col, outline="", tags=self.tag)
            cx_, cy_ = (bx0 + bx1) / 2, (by0 + by1) / 2
            for j in range(22):                              # soft glow in the center (dense steps — no visible banding)
                r = 0.55 - j * 0.021
                rr = min(bx1 - bx0, by1 - by0) * r
                k = (j + 1) / 22 * fade_in * (1 - fade_out)
                c.create_oval(cx_ - rr * 1.7, cy_ - rr, cx_ + rr * 1.7, cy_ + rr,
                              fill=_mix(col, glow_c, k), outline="", tags=self.tag)
            bg = col if (fade_out > 0 or fade_in < 1) else base
        cy, cx = y0 + h / 2, x0 + w / 2
        s = min(46, h * 0.45)
        pad = 18
        lx, rx = x0 + pad + s, x0 + w - pad - s
        shake = 0.0
        if self.mode == A_LOST and t < 0.38:
            shake = math.sin(t * 1000 / 22) * 6 * (1 - t / 0.38)
        lx += shake
        rx += shake
        left, right, rk = GREEN, GREEN, 1.0
        m = self.mode
        if m == A_OPEN:
            p = _ease(min(1.0, t / 0.9))
            fade = 0.0 if t < 1.1 else min(1.0, (t - 1.1) / 0.4)
            c.create_line(lx, cy, lx + (rx - lx) * p, cy, fill=_mix(GREEN, bg, fade), width=3,
                          capstyle="round", tags=self.tag)
            if t > 0.45:
                self._ring(cx + shake, cy, (t - 0.45) / 0.9, 95, GREEN, 2)
        elif m == A_LINK:
            # 5.4: the beam flows from THIS device (left) to the remote (right) with a bright "packet" at its tip
            fo = 0.0 if t < LINK_SECS - 0.3 else min(1.0, (t - (LINK_SECS - 0.3)) / 0.3)
            p = _ease(min(1.0, t / 0.75))
            head = lx + (rx - lx) * p
            gcol = _mix(GREEN, bg, fo)
            self._glow_line(lx, cy, head, gcol, bg)
            if p < 1.0:
                for r, k in ((9, 0.7), (6, 0.35), (3, 0.0)):
                    c.create_oval(head - r, cy - r, head + r, cy + r, fill=_mix(_mix(GREEN, WHITE, 0.5), bg, k),
                                  outline="", tags=self.tag)
            if t > 0.75:
                q = (t - 0.75) / 0.35
                rk = 1 + 0.22 * math.sin(math.pi * q) if q < 1 else 1.0
                self._ring(rx + s / 2, cy, (t - 0.75) / 0.6, 120, GREEN, 2, bg, s * 0.6)
                self._ring(rx + s / 2, cy, (t - 0.92) / 0.55, 90, GREEN, 2, bg, s * 0.6)
            else:
                right = GREEN_DIM
            left = _mix(GREEN, bg, fo)
            right = _mix(right, bg, fo)
        elif m == A_CONNECTING:
            right = ORANGE
            ph = (t % 1.4) / 1.4
            p = math.sin(math.pi * ph) * 0.5
            c.create_line(lx, cy, lx + (rx - lx) * p, cy, fill=GREEN, width=3, capstyle="round", tags=self.tag)
            for i in range(2):
                q = ((t + i * 0.7) % 1.4) / 1.1
                self._ring(cx, cy, q, 100, GREEN, 2)
        elif m == A_CONNECTED:
            p = min(1.0, _overshoot(min(1.0, t / 0.45)))
            c.create_line(lx, cy, lx + (rx - lx) * p, cy, fill=GREEN, width=3, capstyle="round", tags=self.tag)
            if t > 0.43:
                q = (t - 0.43) / 0.35
                rk = 1 + 0.18 * math.sin(math.pi * q) if q < 1 else 1.0
                self._ring(cx, cy, (t - 0.43) / 0.45, 130, GREEN, 2)
            else:
                right = GREEN_DIM
        elif m == A_LOST:
            left, right = self._fault_colors()
            p = min(1.0, max(0.0, (t - 0.15) / 0.6))
            col = _mix(RED, bg, p)
            half = (rx - lx) / 2 * (1 - p)
            if half > 0.5:
                c.create_line(lx, cy, lx + half, cy, fill=col, width=3, capstyle="round", tags=self.tag)
                c.create_line(rx - half, cy, rx, cy, fill=col, width=3, capstyle="round", tags=self.tag)
            if 0.15 < t < 0.6 and not self.backdrop:      # 5.5: the ripple stayed as a black circle on the full backdrop
                self._ring(cx + shake, cy, (t - 0.15) / 0.45, 80, RED, 2)
            if t > 0.45:                                   # broken-link mark (✕) in the middle
                k = _ease((t - 0.45) / 0.3)
                self._cross(cx + shake, cy, 9 * k, _mix(bg, RED, k))
        elif m == A_RETRY:
            left, right = self._fault_colors()
            blink = 0.35 + 0.65 * abs(math.sin(t / 0.42))
            c.create_line(lx, cy, rx, cy, fill=_mix(bg, RED, blink), width=3, dash=(8, 7),
                          tags=self.tag)
            self._cross(cx, cy, 9, _mix(bg, RED, 1.0 - 0.5 * blink))
        self._device(self.left, x0 + pad + s / 2 + shake, cy, s, left)
        self._device(self.right, x0 + w - pad - s / 2 + shake, cy, s, right, rk)
        c.tag_raise(self.tag)
        try:
            c.tag_raise("beammsg")                     # message and button always above the beam
        except tk.TclError:
            pass


# ---------------------------------------------------------------- 5.4: opening animation
SPLASH_SECS = 3.3
_WORD = "SamirBeam"


def tr_caption(az, en):
    try:
        from .common import tr
        return tr(az, en)
    except Exception:
        return az


def splash_state(t, widths):
    """State of the opening animation at time t (same math as SplashView in the APK).
    widths — final width of each letter (px). Returns: letters [(dx, dy, scale, angle, alpha, shine)],
    underline (0..1), sparks (0..1 or None), glow (0..1), subtitle_chars (int)."""
    letters = []
    total = sum(widths)
    sweep = None
    if 0.95 <= t <= 1.55:                              # the light band sweeps left to right
        sweep = -0.15 * total + (t - 0.95) / 0.6 * 1.3 * total
    x = 0.0
    for i, wd in enumerate(widths):
        start = 0.07 * i
        p = (t - start) / 0.55
        e = _back(p)
        lin = max(0.0, min(1.0, p))
        dy = (1 - e) * -70                             # drops from above, overshoots a little and comes back
        scale = 0.35 + 0.65 * e if p < 1 else 1.0
        angle = (1 - lin) * (28 if i % 2 == 0 else -28)
        alpha = max(0.0, min(1.0, p * 2.2))
        cxl = x + wd / 2
        shine = 0.0
        if sweep is not None:
            shine = max(0.0, 1 - abs(cxl - sweep) / (0.12 * total + 1))
        letters.append((0.0, dy, max(0.05, scale), angle, alpha, shine))
        x += wd
    underline = _ease((t - 0.85) / 0.5) if t > 0.85 else 0.0
    sparks = (t - 1.3) / 0.6 if 1.3 <= t <= 1.9 else None
    glow = _ease(t / 1.0) * (0.85 + 0.15 * math.sin(max(0.0, t - 1.0) * 4)) if t > 0 else 0.0
    sub = int(max(0.0, t - 1.15) / 0.03)
    return letters, underline, sparks, glow, sub


def scene_state(t):
    """5.4: the "control" scene in the opening (same timings as the APK SplashView).
    Phase 1 (1.35–2.25 s): phone to computer — a touch on the phone, the signal goes to the computer, the cursor moves and clicks.
    Phase 2 (2.25–3.15 s): computer to phone — a click on the computer, the signal goes to the phone, a finger swipes the screen.
    Returns: dict (vis, phase, u, tap, packet, act)."""
    vis = _ease((t - 1.0) / 0.35)
    st = {"vis": vis, "phase": 0, "u": 0.0, "tap": None, "packet": None, "act": None, "cap": 0.0}
    for ph, start in ((1, 1.35), (2, 2.25)):
        if start <= t < start + 0.9 or (ph == 2 and t >= start + 0.9):
            u = min(1.0, (t - start) / 0.9)
            st["phase"], st["u"] = ph, u
            st["tap"] = u / 0.18 if u < 0.18 else None
            st["packet"] = _ease((u - 0.12) / 0.43) if u >= 0.12 else None
            st["act"] = (u - 0.5) / 0.5 if u >= 0.5 else None
            st["cap"] = min(1.0, u / 0.12, (1.0 - u) / 0.1 + (1.0 if ph == 2 else 0.0))
    return st


class Splash:
    """Opening animation on a Canvas. font_for(size) → Tk font; measure(text, size) → width (px)."""

    def __init__(self, canvas, w, h, bg, text_col, accent, muted, font_for, measure, subtitle, cy=None):
        self.c, self.w, self.h, self.bg = canvas, w, h, bg
        self.text_col, self.accent, self.muted = text_col, accent, muted
        self.font_for, self.measure, self.subtitle = font_for, measure, subtitle
        self.size = 30
        self.widths = [measure(ch, self.size) for ch in _WORD]
        self.total = sum(self.widths)
        self.cx = w / 2
        self.cy = cy if cy is not None else h * 0.2
        self.sy = self.cy + 150                        # 5.4: center of the control scene
        self.captions = (tr_caption("Telefondan kompüteri idarə et", "Control a PC from your phone"),
                         tr_caption("Kompüterdən telefonu idarə et", "Control your phone from a PC"))
        self.t0 = time.time()
        self.job = None
        self.anim = anim_on()

    def start(self):
        self._loop()

    def _loop(self):
        self.job = None
        t = (time.time() - self.t0) if self.anim else SPLASH_SECS
        try:
            self.draw(t)
        except tk.TclError:
            return
        if t < SPLASH_SECS and self.anim:
            try:
                self.job = self.c.after(16, self._loop)
            except tk.TclError:
                pass

    def draw(self, t):
        c = self.c
        c.delete("splash")
        letters, underline, sparks, glow, sub = splash_state(t, self.widths)
        cx, cy, total = self.cx, self.cy, self.total
        # soft green glow in the background
        if glow > 0:
            for j in range(10):
                r = 1.0 - j * 0.07
                k = 0.03 + j * 0.022
                rx_, ry_ = total * 0.78 * r, 64 * r
                c.create_oval(cx - rx_, cy - ry_, cx + rx_, cy + ry_, outline="",
                              fill=_mix(self.bg, self.accent, k * glow), tags="splash")
        # letters
        x = cx - total / 2
        for i, (ch, wd) in enumerate(zip(_WORD, self.widths)):
            _dx, dy, scale, angle, alpha, shine = letters[i]
            base = self.text_col if i < 5 else self.accent
            col = _mix(self.bg, base, alpha)
            if shine > 0:
                col = _mix(col, WHITE, shine * 0.85)
            size = max(1, int(round(self.size * scale)))
            if alpha > 0:
                c.create_text(x + wd / 2, cy + dy, text=ch, font=self.font_for(size), fill=col,
                              angle=angle, tags="splash")
            x += wd
        # glowing beam line below — opens from the middle outwards
        uy = cy + 30
        if underline > 0:
            half = (total / 2 + 24) * underline
            for wdt, k in ((9, 0.85), (5, 0.6), (3, 0.25)):
                c.create_line(cx - half, uy, cx + half, uy, width=wdt, capstyle="round",
                              fill=_mix(self.accent, self.bg, k), tags="splash")
            c.create_line(cx - half, uy, cx + half, uy, width=2, capstyle="round",
                          fill=_mix(self.accent, WHITE, 0.3), tags="splash")
            if sparks is not None:                     # sparks scatter from the ends
                for side in (-1, 1):
                    for j, (ang, sp) in enumerate(((-0.5, 1.0), (0.0, 1.25), (0.5, 0.9), (-0.25, 0.7),
                                                  (0.3, 1.1))):
                        d = 8 + 46 * _ease(sparks) * sp
                        px = cx + side * (half + math.cos(ang) * d)
                        py = uy + math.sin(ang) * d * 0.8
                        r = 2.6 * (1 - sparks) + 0.6
                        c.create_oval(px - r, py - r, px + r, py + r, outline="",
                                      fill=_mix(_mix(self.accent, WHITE, 0.4), self.bg, sparks), tags="splash")
        # subtitle — typed letter by letter
        if sub > 0:
            c.create_text(cx, uy + 28, text=self.subtitle[:sub], font=self.font_for(11, bold=False),
                          fill=self.muted, tags="splash")
        self._scene(t)

    # ------------------------------------------------ 5.4: phone ⇄ computer control scene
    def _scene(self, t):
        st = scene_state(t)
        vis = st["vis"]
        if vis <= 0:
            return
        c, bg, acc = self.c, self.bg, self.accent
        cx, sy = self.cx, self.sy
        s = 52
        px_, pcx = cx - 120, cx + 120                     # phone on the left, computer on the right
        dim = _mix(bg, acc, 0.45 * vis)
        phase, u = st["phase"], st["u"]
        src_phone = phase == 1
        hi_phone = phase == 2 and st["act"] is not None
        hi_pc = phase == 1 and st["act"] is not None
        # devices
        pw, ph_ = s * 0.52, s * 0.92
        pcol = _mix(bg, acc, vis) if (hi_phone or (src_phone and u < 0.5)) else dim
        c.create_rectangle(px_ - pw / 2, sy - ph_ / 2, px_ + pw / 2, sy + ph_ / 2, outline=pcol, width=2,
                           tags="splash")
        c.create_line(px_ - pw * 0.18, sy + ph_ * 0.38, px_ + pw * 0.18, sy + ph_ * 0.38, fill=pcol, width=2,
                      tags="splash")
        mw, mh = s * 1.1, s * 0.7
        mt = sy - mh / 2 - s * 0.1
        ccol = _mix(bg, acc, vis) if (hi_pc or (not src_phone and phase and u < 0.5)) else dim
        c.create_rectangle(pcx - mw / 2, mt, pcx + mw / 2, mt + mh, outline=ccol, width=2, tags="splash")
        c.create_line(pcx, mt + mh, pcx, mt + mh + s * 0.16, fill=ccol, width=2, tags="splash")
        c.create_line(pcx - mw * 0.22, mt + mh + s * 0.18, pcx + mw * 0.22, mt + mh + s * 0.18, fill=ccol, width=2,
                      tags="splash")
        # faint path between them
        a, b = px_ + pw / 2 + 10, pcx - mw / 2 - 10
        c.create_line(a, sy, b, sy, fill=_mix(bg, acc, 0.18 * vis), width=2, dash=(4, 6), tags="splash")
        if not phase:
            return
        # 1) touch / click ripple at the source
        sx = px_ if src_phone else pcx
        syy = sy if src_phone else mt + mh / 2
        if st["tap"] is not None:
            q = st["tap"]
            r = 4 + 16 * _ease(q)
            c.create_oval(sx - r, syy - r, sx + r, syy + r, outline=_mix(_mix(acc, WHITE, 0.4), bg, q), width=2,
                          tags="splash")
            c.create_oval(sx - 3, syy - 3, sx + 3, syy + 3, fill=_mix(WHITE, bg, q), outline="", tags="splash")
        # 2) signal line: from source to target
        if st["packet"] is not None:
            p = st["packet"]
            x1, x2 = (a, b) if src_phone else (b, a)
            head = x1 + (x2 - x1) * p
            fade = 0.0 if u < 0.75 else (u - 0.75) / 0.25
            for wd, k in ((7, 0.75), (4, 0.45)):
                c.create_line(x1, sy, head, sy, fill=_mix(_mix(acc, bg, k), bg, fade), width=wd, capstyle="round",
                              tags="splash")
            c.create_line(x1, sy, head, sy, fill=_mix(_mix(acc, WHITE, 0.3), bg, fade), width=2,
                          capstyle="round", tags="splash")
            if p < 1:
                for r, k in ((7, 0.6), (3, 0.0)):
                    c.create_oval(head - r, sy - r, head + r, sy + r, fill=_mix(_mix(acc, WHITE, 0.5), bg, k),
                                  outline="", tags="splash")
            # arrowhead — so the direction is clear
            d = 1 if src_phone else -1
            ax = x2 - d * 2
            c.create_line(ax - d * 9, sy - 6, ax, sy, ax - d * 9, sy + 6, fill=_mix(acc, bg, fade * 0.8), width=2,
                          tags="splash")
        # 3) action at the target
        if st["act"] is not None:
            q = st["act"]
            if src_phone:                                  # on the computer the cursor moves and clicks
                k = _ease(min(1.0, q / 0.6))
                x = pcx - mw * 0.25 + mw * 0.4 * k
                y = mt + mh * 0.3 + mh * 0.35 * k
                col = _mix(WHITE, bg, max(0.0, (q - 0.85) / 0.15))
                c.create_polygon(x, y, x, y + 13, x + 3.5, y + 9.5, x + 6.5, y + 15, x + 8.5, y + 14, x + 5.5, y + 8.5,
                                 x + 10, y + 8.5, fill=col, outline=_mix(bg, col, 0.5), tags="splash")
                if q > 0.6:
                    cq = (q - 0.6) / 0.4
                    r = 3 + 12 * _ease(cq)
                    c.create_oval(x - r, y - r, x + r, y + r, outline=_mix(acc, bg, cq), width=2, tags="splash")
            else:                                          # on the phone a finger swipes the screen
                k = _ease(min(1.0, q / 0.7))
                y0 = sy + ph_ * 0.25
                y = y0 - ph_ * 0.45 * k
                col = _mix(_mix(acc, WHITE, 0.5), bg, max(0.0, (q - 0.8) / 0.2))
                c.create_line(px_, y0, px_, y, fill=_mix(acc, bg, 0.55 + 0.45 * max(0.0, (q - 0.6) / 0.4)),
                              width=3, capstyle="round", tags="splash")
                c.create_oval(px_ - 5, y - 5, px_ + 5, y + 5, fill=col, outline="", tags="splash")
        # 4) caption
        cap = max(0.0, min(1.0, st["cap"])) * vis
        if cap > 0:
            c.create_text(cx, sy + 52, text=self.captions[phase - 1], font=self.font_for(10),
                          fill=_mix(bg, acc, cap), tags="splash")
