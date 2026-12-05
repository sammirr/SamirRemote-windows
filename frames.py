"""Screen frames: send only changed regions, merge on the client,
adaptive send window and automatic quality."""
import collections
import io
import struct
import threading
import time

from PIL import Image, ImageChops

# F message: seq, full width, full height, patch count; then for each patch: x, y, jpeg length, jpeg
FRAME_HDR = struct.Struct("!IHHH")
PATCH_HDR = struct.Struct("!HHI")
ACK = struct.Struct("!I")
VIDEO_HDR = struct.Struct("!IBHH")   # seq, flags(bit0=keyframe), w, h  + Annex-B access unit

MAX_INFLIGHT = 4          # maximum number of frames in flight
MIN_BUDGET = 64 * 1024    # minimum bytes allowed in flight
QUEUE_TIME = 0.15         # at most ~0.15 s of data in flight (so latency doesn't build up)
BAND = 32                 # height of the comparison strip (pixels)
ALIGN = 16                # align with JPEG blocks (no seams at the edges)
FULL_RATIO = 0.6          # if the changed area is larger than this, send a full frame
MAX_RECTS = 16
INFLIGHT_TIMEOUT = 3.0    # a frame with no ack for this many seconds is considered "lost" (so the stream doesn't stall)

# Auto mode levels (weakest to strongest)
AUTO_LEVELS = [
    {"w": 1024, "q": 40, "sub": 2, "fps": 12},
    {"w": 1280, "q": 50, "sub": 2, "fps": 15},
    {"w": 1600, "q": 60, "sub": 2, "fps": 20},
    {"w": 0,    "q": 70, "sub": 2, "fps": 25},
    {"w": 0,    "q": 82, "sub": 0, "fps": 30},
]
AUTO_START = 3


def target_size(w, h, max_w, view):
    k = 1.0
    if max_w and w > max_w:
        k = min(k, max_w / w)
    if view:
        vw, vh = view
        k = min(k, vw / w, vh / h)
    return max(1, int(w * k)), max(1, int(h * k))


def merge_rects(rects):
    """Merges rectangles of neighboring strips (without too much extra area)."""
    out = []
    for r in rects:
        if out:
            c = out[-1]
            if r[1] <= c[3] + 1:
                u = [min(c[0], r[0]), c[1], max(c[2], r[2]), max(c[3], r[3])]
                ua = (u[2] - u[0]) * (u[3] - u[1])
                sa = (c[2] - c[0]) * (c[3] - c[1]) + (r[2] - r[0]) * (r[3] - r[1])
                if ua <= sa * 1.5 + 4096:
                    out[-1] = u
                    continue
        out.append(list(r))
    if len(out) > MAX_RECTS:
        out = [[min(r[0] for r in out), min(r[1] for r in out),
                max(r[2] for r in out), max(r[3] for r in out)]]
    return out


class FrameEncoder:
    """Server: compares the screen strip by strip and JPEG-encodes only the changed rectangles."""

    def __init__(self):
        self.prev_raw = None
        self.key = None

    def reset(self):
        self.prev_raw = None
        self.key = None

    def dirty_rects(self, size, raw):
        """Changed rectangles in capture size; None = a full frame is needed."""
        w, h = size
        stride = w * 4
        prev = self.prev_raw
        rects = []
        for y in range(0, h, BAND):
            y1 = min(h, y + BAND)
            s, e = y * stride, y1 * stride
            a = raw[s:e]
            b = prev[s:e]
            if a == b:                         # comparison at C speed
                continue
            ia = Image.frombytes("RGB", (w, y1 - y), a, "raw", "BGRX")
            ib = Image.frombytes("RGB", (w, y1 - y), b, "raw", "BGRX")
            bb = ImageChops.difference(ia, ib).getbbox()
            if bb:
                rects.append((bb[0], y + bb[1], bb[2], y + bb[3]))
        return merge_rects(rects)

    def encode(self, size, raw, cfg, view=None):
        """(full_width, full_height, [(x, y, jpeg), ...]) or None if nothing changed."""
        w, h = size
        tw, th = target_size(w, h, cfg["w"], view)
        key = (size, (tw, th))
        full = self.prev_raw is None or self.key != key
        rects = None
        if not full:
            if raw == self.prev_raw:
                return None
            rects = self.dirty_rects(size, raw)
            if not rects:
                self.prev_raw = raw
                return None
            area = sum((r[2] - r[0]) * (r[3] - r[1]) for r in rects)
            full = area > FULL_RATIO * w * h
        self.prev_raw = raw
        self.key = key

        img = Image.frombytes("RGB", size, raw, "raw", "BGRX")
        if (tw, th) != size:
            img = img.resize((tw, th), Image.BILINEAR, reducing_gap=2.0)
        if full:
            boxes = [(0, 0, tw, th)]
        else:
            kx, ky = tw / w, th / h
            boxes = []
            for r in rects:
                x0 = max(0, int(r[0] * kx) - 1) // ALIGN * ALIGN
                y0 = max(0, int(r[1] * ky) - 1) // ALIGN * ALIGN
                x1 = min(tw, -(-(int(r[2] * kx) + 2) // ALIGN) * ALIGN)
                y1 = min(th, -(-(int(r[3] * ky) + 2) // ALIGN) * ALIGN)
                if x1 > x0 and y1 > y0:
                    boxes.append((x0, y0, x1, y1))
        patches = []
        for box in boxes:
            part = img if box == (0, 0, tw, th) else img.crop(box)
            buf = io.BytesIO()
            part.save(buf, "JPEG", quality=cfg["q"], subsampling=cfg["sub"])
            patches.append((box[0], box[1], buf.getvalue()))
        return tw, th, patches


def pack_frame(seq, fw, fh, patches):
    parts = [FRAME_HDR.pack(seq, fw, fh, len(patches))]
    for x, y, jpeg in patches:
        parts.append(PATCH_HDR.pack(x, y, len(jpeg)))
        parts.append(jpeg)
    return b"".join(parts)


def unpack_frame(data):
    seq, fw, fh, n = FRAME_HDR.unpack_from(data)
    off = FRAME_HDR.size
    patches = []
    for _ in range(n):
        x, y, ln = PATCH_HDR.unpack_from(data, off)
        off += PATCH_HDR.size
        patches.append((x, y, data[off:off + ln]))
        off += ln
    return seq, fw, fh, patches


def decode_patches(patches):
    out = []
    for x, y, jpeg in patches:
        im = Image.open(io.BytesIO(jpeg))
        im.load()
        if im.mode != "RGB":
            im = im.convert("RGB")
        out.append((x, y, im))
    return out


class FrameComposer:
    """Client: pastes incoming patches onto the full image."""

    def __init__(self):
        self.full = None

    def apply(self, fw, fh, decoded):
        if self.full is None or self.full.size != (fw, fh):
            self.full = Image.new("RGB", (fw, fh))
        for x, y, im in decoded:
            self.full.paste(im, (x, y))
        return self.full


class FlowWindow:
    """Server: how much can be sent without client acks (based on connection speed)."""

    def __init__(self):
        self.inflight = collections.OrderedDict()   # seq -> (time, size)
        self.acked = collections.deque()             # (time, size) for the last 2 seconds
        self.rtt = None

    def bandwidth(self):
        now = time.time()
        while self.acked and now - self.acked[0][0] > 2.0:
            self.acked.popleft()
        if len(self.acked) < 3:
            return 0.0
        span = max(0.5, now - self.acked[0][0])
        return sum(s for _, s in self.acked) / span

    def budget(self):
        return max(MIN_BUDGET, self.bandwidth() * QUEUE_TIME)

    def expire(self, now=None):
        """Drop very old (unacknowledged) frames. They used to stay forever and the stream
        froze at 0 fps (e.g. when the client lost an ack or sent it late)."""
        now = now or time.time()
        dropped = 0
        while self.inflight:
            seq, (t, _size) = next(iter(self.inflight.items()))
            if now - t <= INFLIGHT_TIMEOUT:
                break
            self.inflight.pop(seq)
            dropped += 1
        return dropped

    def can_send(self):
        if not self.inflight:
            return True
        if self.expire():
            if not self.inflight:
                return True
        if len(self.inflight) >= MAX_INFLIGHT:
            return False
        return sum(s for _, s in self.inflight.values()) < self.budget()

    def on_sent(self, seq, size):
        self.inflight[seq] = (time.time(), size)

    def on_ack(self, seq):
        """Returns the round-trip time of the acknowledged frame."""
        rtt = None
        now = time.time()
        for s in [k for k in self.inflight if k <= seq]:
            t, size = self.inflight.pop(s)
            self.acked.append((now, size))
            if s == seq:
                rtt = now - t
        if rtt is not None:
            self.rtt = rtt if self.rtt is None else 0.8 * self.rtt + 0.2 * rtt
        return rtt


class AutoQuality:
    """Raises/lowers quality based on frame round-trip time."""

    SLOW = 0.40     # seconds: above this — lower the quality
    VERY_SLOW = 0.70  # seconds: if even one frame is this late — lower right away
    FAST = 0.15     # seconds: below this (for a long time) — raise
    UP_AFTER = 20   # how many consecutive fast frames before raising (raises sooner)

    def __init__(self, level=AUTO_START):
        self.level = level
        self.ema = None
        self.good = 0

    @property
    def cfg(self):
        return AUTO_LEVELS[self.level]

    def on_rtt(self, rtt):
        if rtt > self.VERY_SLOW and self.level > 0:      # sharp spike — step down right away
            self.level -= 1
            self.ema, self.good = None, 0
            return True
        self.ema = rtt if self.ema is None else 0.7 * self.ema + 0.3 * rtt
        if self.ema > self.SLOW and self.level > 0:
            self.level -= 1
            self.ema, self.good = None, 0
            return True
        if self.ema < self.FAST:
            self.good += 1
            if self.good >= self.UP_AFTER and self.level < len(AUTO_LEVELS) - 1:
                self.level += 1
                self.ema, self.good = None, 0
                return True
        else:
            self.good = 0
        return False


class RateMeter:
    """Per-second rate (frames / bytes) — for statistics."""

    def __init__(self, window=2.0):
        self.window = window
        self.items = collections.deque()
        self.lock = threading.Lock()          # 6.2: stats are read from a separate thread

    def add(self, n=1):
        with self.lock:
            self.items.append((time.time(), n))

    def rate(self):
        now = time.time()
        with self.lock:
            while self.items and now - self.items[0][0] > self.window:
                self.items.popleft()
            return sum(n for _, n in self.items) / self.window
