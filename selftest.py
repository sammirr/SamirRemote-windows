"""6.7: self-test of a built SamirBeam (mainly SamirBeam.exe): `SamirBeam.exe --selftest <report.txt>`.

Checks that everything the program needs is really inside the exe and works on this Windows:
libraries, screen capture, tray icon, sounds, TLS, H.264 decoding (PyAV and ffmpeg, with a real
encoded test video) and a complete host ↔ viewer session over loopback with TLS.
Writes a plain-text report and exits with 0 (all critical checks passed) or 1.
The GitHub build runs it on the freshly built exe and on the installed copy after a silent Setup.
"""
import os
import re
import socket
import subprocess
import sys
import tempfile
import threading
import time
import traceback

LINES = []
FAILED = []


def _check(name, fn, critical=True):
    t0 = time.time()
    try:
        info = fn()
        LINES.append(f"OK    {name} ({time.time() - t0:.1f}s){': ' + str(info) if info not in (None, '') else ''}")
        return True
    except Exception as ex:
        tag = "FAIL " if critical else "WARN "
        LINES.append(f"{tag} {name}: {ex!r}")
        LINES.append("      " + traceback.format_exc().strip().replace("\n", "\n      ")[-1500:])
        if critical:
            FAILED.append(name)
        return False


# ------------------------------------------------------------ individual checks
def _imports():
    import PIL
    from PIL import Image, ImageTk  # noqa
    import mss  # noqa
    import pynput  # noqa
    from pynput import keyboard, mouse  # noqa
    import pystray  # noqa
    import tkinterdnd2  # noqa
    import imageio_ffmpeg  # noqa
    return f"Pillow {PIL.__version__}"


def _pyav():
    import av
    return f"PyAV {av.__version__}"


def _app_modules():
    from app import (audio_out, client_core, common, config, frames, fx, h264_decode, host,  # noqa
                     platform_io, setup_check, tls, tray, ui_dialogs, ui_main, ui_theme, ui_viewer, winutil)
    return f"SamirBeam {common.APP_VERSION}"


def _tk():
    import tkinter as tk
    from tkinterdnd2 import TkinterDnD
    root = TkinterDnD.Tk()                    # also loads the tkdnd (drag & drop) native library
    root.withdraw()
    v = root.tk.call("info", "patchlevel")
    root.update()
    root.destroy()
    return f"Tk {v} + tkdnd"


def _tray_icon():
    from app.tray import make_icon_image
    img = make_icon_image(size=64)
    return f"{img.size[0]}x{img.size[1]}"


def _sound():
    from app import fx
    data = fx.wav_bytes(fx.CONNECTED, 70)
    if len(data) < 10000:
        raise RuntimeError(f"wav too small: {len(data)}")
    return f"{len(data) // 1024} KB wav"


def _capture():
    from app.platform_io import MssCapture
    with MssCapture() as cap:
        mons = cap.monitors()
        (w, h), px = cap.grab(mons[1] if len(mons) > 1 else mons[0])
    if not px or w <= 0 or h <= 0:
        raise RuntimeError("empty screenshot")
    return f"{w}x{h}, {len(mons) - 1} monitor(s)"


def _tls():
    from app import tls
    s = tls.server_context()
    c = tls.client_context()
    return f"{type(s).__name__}/{type(c).__name__}"


# ------------------------------------------------------------ H.264
def _test_stream():
    """A real H.264 Annex-B stream (320x240, 12 frames) made with the bundled ffmpeg."""
    from app.h264_decode import _find_ffmpeg, NO_WINDOW, _hidden_startupinfo
    ff = _find_ffmpeg()
    if not ff:
        raise RuntimeError("ffmpeg not found")
    last = None
    # like the phone's encoder: baseline, no B-frames, one slice per frame (decoders output every frame at once)
    for codec, extra in (("libx264", ["-profile:v", "baseline", "-tune", "zerolatency", "-threads", "1"]),
                         ("libopenh264", []), ("h264_mf", [])):
        p = subprocess.run([ff, "-hide_banner", "-loglevel", "error", "-f", "lavfi",
                            "-i", "testsrc=size=320x240:rate=10", "-frames:v", "12", "-pix_fmt", "yuv420p",
                            "-c:v", codec] + extra + ["-bf", "0", "-bsf:v", "h264_mp4toannexb", "-f", "h264", "-"],
                           capture_output=True, timeout=60, creationflags=NO_WINDOW,
                           startupinfo=_hidden_startupinfo())
        if p.returncode == 0 and len(p.stdout) > 500:
            return p.stdout, codec
        last = p.stderr.decode("utf-8", "replace")[-300:]
    raise RuntimeError(f"couldn't encode a test video: {last}")


def _access_units(data):
    starts = [m.start() for m in re.finditer(rb"\x00\x00\x01", data)]
    starts = [s - 1 if s > 0 and data[s - 1] == 0 else s for s in starts]
    starts.append(len(data))
    aus, cur = [], b""
    for i in range(len(starts) - 1):
        nal = data[starts[i]:starts[i + 1]]
        j = 0
        while j < len(nal) and nal[j] == 0:
            j += 1
        t = nal[j + 1] & 0x1F if j + 1 < len(nal) else 0
        cur += nal
        if t in (1, 5):                          # a slice ends an access unit (1 slice per frame here)
            aus.append(cur)
            cur = b""
    if cur:
        aus.append(cur)
    return aus


_STREAM = {}


def _decode(kind):
    if "aus" not in _STREAM:
        data, codec = _test_stream()
        _STREAM["aus"] = _access_units(data)
        _STREAM["codec"] = codec
    from app import h264_decode as hd
    dec = hd.PyAVDecoder(320, 240) if kind == "pyav" else hd.FFmpegDecoder(320, 240)
    got = 0
    try:
        for au in _STREAM["aus"]:
            dec.feed(au)
            while dec.get(timeout=0.05 if kind == "ffmpeg" else 0) is not None:
                got += 1
        t0 = time.time()
        while time.time() - t0 < 4 and got < 10:
            if dec.get(timeout=0.3) is not None:
                got += 1
    finally:
        dec.close()
    if got < 3:
        raise RuntimeError(f"only {got} of 12 frames decoded")
    return f"{got}/12 frames ({_STREAM['codec']})"


# ------------------------------------------------------------ full session
class _NoInput:
    def move(self, x, y): pass
    def button(self, b, d): pass
    def scroll(self, dy): pass
    def key(self, down, special=None, ch=None): pass
    def release_all(self): pass


class _FakeCapture:
    def __enter__(self):
        return self

    def __exit__(self, *a):
        pass

    def monitors(self):
        m = {"left": 0, "top": 0, "width": 320, "height": 200}
        return [m, m]

    def grab(self, mon):
        t = int(time.time() * 10) % 255
        return (320, 200), bytes([t, 80, 160, 255]) * (320 * 200)


def _session(real_capture):
    from app import common
    from app.client_core import ClientHandlers, ClientSession
    from app.host import HostCallbacks, HostServer
    from app.platform_io import MssCapture

    class CB(HostCallbacks):
        def ask_approval(self, name, ip):
            return True

    count = {"frames": 0, "stats": 0}

    class H(ClientHandlers):
        def frame(self, fw, fh, patches):
            count["frames"] += 1

        def stats(self, d):
            count["stats"] += 1

    s0 = socket.socket()
    s0.bind(("127.0.0.1", 0))
    port = s0.getsockname()[1]
    s0.close()
    st = {"mode": common.MODE_ASK, "salt": None, "key": None, "name": "SELFTEST",
          "inbox": tempfile.gettempdir(), "tls_required": True}
    srv = HostServer(lambda: st, CB(), MssCapture if real_capture else _FakeCapture, _NoInput, port,
                     bind="127.0.0.1")
    srv.start()
    sess = None
    try:
        h = H()
        sess = ClientSession("127.0.0.1", port, h, use_tls=True)
        sess.open(lambda hello: None, "selftest")
        if not sess.tls:
            raise RuntimeError("the session isn't encrypted (TLS)")
        t0 = time.time()
        while time.time() - t0 < 10 and (count["frames"] < 2 or count["stats"] < 2):
            time.sleep(0.2)
        if count["frames"] < 1:
            raise RuntimeError(f"no frames in 10 s (stats={count['stats']})")
        return f"TLS, {count['frames']} frames, {count['stats']} heartbeats"
    finally:
        try:
            if sess:
                sess.close()
        except Exception:
            pass
        srv.stop()


# ------------------------------------------------------------ main
def run(report_path):
    os.environ.setdefault("APPDATA", tempfile.gettempdir())
    LINES.append(f"SamirBeam self-test — {time.strftime('%Y-%m-%d %H:%M:%S')}")
    LINES.append(f"exe: {sys.executable}  frozen={getattr(sys, 'frozen', False)}  python={sys.version.split()[0]}")
    _check("libraries", _imports)
    have_av = _check("PyAV (fast phone video)", _pyav, critical=False)
    _check("SamirBeam modules", _app_modules)
    _check("Tk window + drag & drop", _tk)
    _check("tray icon", _tray_icon)
    _check("sounds", _sound)
    _check("TLS", _tls)
    _check("screen capture (mss)", _capture, critical=False)
    ff_ok = _check("H.264 decode via ffmpeg", lambda: _decode("ffmpeg"), critical=False)
    av_ok = have_av and _check("H.264 decode via PyAV", lambda: _decode("pyav"), critical=False)
    if not (ff_ok or av_ok):
        FAILED.append("H.264 decoding")
        LINES.append("FAIL  H.264 decoding: neither PyAV nor ffmpeg could decode the test video")
    if not _check("host <-> viewer session (real screen)", lambda: _session(True), critical=False):
        _check("host <-> viewer session (test screen)", lambda: _session(False))
    LINES.append("")
    LINES.append("RESULT: " + ("PASS" if not FAILED else "FAIL — " + ", ".join(FAILED)))
    text = "\n".join(LINES) + "\n"
    try:
        with open(report_path, "w", encoding="utf-8") as f:
            f.write(text)
    except OSError:
        pass
    return 0 if not FAILED else 1
