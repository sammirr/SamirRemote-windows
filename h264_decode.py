"""H.264 decoder — on the computer. Three options: PyAV (pip install av), imageio-ffmpeg, or system ffmpeg.
All expose the same interface: feed(au_bytes, w, h) -> yield RGB frames (bytes, w, h).
ffmpeg runs in low_delay mode for low latency."""
import shutil
import struct
import subprocess
import sys
import threading
import queue

# Windows: ffmpeg is a console program — started without flags it opens an empty black CMD window.
NO_WINDOW = 0x08000000 if sys.platform == "win32" else 0      # CREATE_NO_WINDOW


def _hidden_startupinfo():
    if sys.platform != "win32":
        return None
    si = subprocess.STARTUPINFO()
    si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
    si.wShowWindow = 0                                         # SW_HIDE
    return si


def _find_ffmpeg():
    exe = shutil.which("ffmpeg")
    if exe:
        return exe
    try:
        import imageio_ffmpeg
        return imageio_ffmpeg.get_ffmpeg_exe()
    except Exception:
        return None


class FFmpegDecoder:
    """You give it Annex-B access units, you get RGB frames. Via an ffmpeg subprocess."""
    kind = "ffmpeg"

    def __init__(self, width, height, ffmpeg=None):
        self.w, self.h = width, height
        self.frame_size = width * height * 3
        self.exe = ffmpeg or _find_ffmpeg()
        if not self.exe:
            raise RuntimeError("ffmpeg not found")
        self.frames = queue.Queue(maxsize=4)
        self.alive = True
        self.proc = subprocess.Popen(
            [self.exe, "-hide_banner", "-loglevel", "quiet",
             "-probesize", "8000", "-analyzeduration", "0", "-flags", "low_delay",
             "-f", "h264", "-i", "pipe:0",
             "-f", "rawvideo", "-pix_fmt", "rgb24", "-"],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            bufsize=0, creationflags=NO_WINDOW, startupinfo=_hidden_startupinfo())
        threading.Thread(target=self._reader, daemon=True).start()

    def _reader(self):
        buf = bytearray()
        out = self.proc.stdout
        fs = self.frame_size
        while self.alive:
            try:
                chunk = out.read(65536)
            except Exception:
                chunk = b""
            if not chunk:
                self.alive = False          # ffmpeg ended/died — the client notices and reopens the decoder
                break
            buf += chunk
            while len(buf) >= fs:
                frame = bytes(buf[:fs]); del buf[:fs]
                try:
                    self.frames.put_nowait(frame)
                except queue.Full:
                    try:
                        self.frames.get_nowait(); self.frames.put_nowait(frame)
                    except queue.Empty:
                        pass

    def feed(self, au):
        try:
            self.proc.stdin.write(au)
            self.proc.stdin.flush()
        except Exception:
            self.alive = False

    def get(self, timeout=1.0):
        try:
            return self.frames.get(timeout=timeout)
        except queue.Empty:
            return None

    def close(self):
        self.alive = False
        proc = self.proc
        try:
            proc.stdin.close()
        except Exception:
            pass
        try:
            proc.terminate()
        except Exception:
            pass

        def reap():                                  # don't leave ffmpeg.exe stuck in the background (they piled up in Task Manager)
            try:
                proc.wait(timeout=2)
            except Exception:
                try:
                    proc.kill()
                    proc.wait(timeout=2)
                except Exception:
                    pass
            for f in (proc.stdout,):
                try:
                    f.close()
                except Exception:
                    pass
        threading.Thread(target=reap, daemon=True).start()




class PyAVDecoder:
    """With PyAV (pip install av) — no process, no CMD window, ~150-200 ms less latency than ffmpeg.
    4.9: doesn't require numpy (frame.to_ndarray used to need numpy, which wasn't installed → it never worked)."""
    kind = "pyav"

    def __init__(self, width, height):
        import av
        self.av = av
        self.cc = av.codec.CodecContext.create("h264", "r")
        try:
            self.cc.thread_count = 1          # many threads = extra frame latency
        except Exception:
            pass
        self.w, self.h = width, height
        self._q = []
        self.alive = True
        self.fed = 0
        self.out = 0
        self.use_parser = False

    def _packets(self, au):
        if self.use_parser:
            return self.cc.parse(au)
        return [self.av.packet.Packet(au)]

    def feed(self, au):
        self.fed += 1
        try:
            for pkt in self._packets(au):
                for frame in self.cc.decode(pkt):
                    img = frame.to_image()            # PIL (rgb24) — numpy not needed
                    if img.size != (self.w, self.h):
                        img = img.resize((self.w, self.h))
                    self._q.append(img.tobytes())
                    self.out += 1
                    if len(self._q) > 4:
                        del self._q[0]
        except Exception:
            if not self.use_parser and self.out == 0 and self.fed >= 3:
                self.use_parser = True                # parser path for some PyAV versions

    def get(self, timeout=0.0):
        return self._q.pop(0) if self._q else None

    def close(self):
        self.alive = False
        try:
            self.cc.close()
        except Exception:
            pass


_AVAILABLE = None


def h264_available():
    """Can H.264 be decoded on this computer (PyAV or ffmpeg)? The result is cached."""
    global _AVAILABLE
    if _AVAILABLE is None:
        try:
            import av  # noqa
            _AVAILABLE = True
        except Exception:
            _AVAILABLE = _find_ffmpeg() is not None
    return _AVAILABLE


PYAV_BAD = False          # PyAV produced no frames in this session → use ffmpeg


def open_decoder(width, height, prefer_pyav=True):
    """Returns the best available decoder: PyAV first (no process), otherwise ffmpeg (hidden process)."""
    if prefer_pyav and not PYAV_BAD:
        try:
            import av  # noqa
            return PyAVDecoder(width, height)
        except Exception:
            pass
    return FFmpegDecoder(width, height)


# ---- test: feed test.h264 split into access units, count decoded frames
if __name__ == "__main__":
    import re, time
    data = open("test.h264", "rb").read()
    # split into access units: a new AU starts at an AUD (type 9) or SPS(7). Simplest robust:
    # split by NAL, group so each slice(1/5) ends an AU.
    starts = [m.start() for m in re.finditer(rb"\x00\x00\x00?\x01", data)]
    starts.append(len(data))
    nals = [data[starts[i]:starts[i+1]] for i in range(len(starts)-1)]
    def nal_type(n):
        i = 2
        while n[i] == 0: i += 1
        return n[i+1] & 0x1f
    aus = []; cur = b""
    for n in nals:
        t = nal_type(n)
        if t in (1, 5) and cur and any(nal_type(x) in (1,5) for x in [cur[:0] or n]):
            pass
        cur += n
        if t in (1, 5):   # slice -> AU boundary
            aus.append(cur); cur = b""
    if cur: aus.append(cur)
    print("access units:", len(aus))
    dec = FFmpegDecoder(480, 270)
    got = []
    for au in aus:
        dec.feed(au)
    time.sleep(1.5)
    while True:
        f = dec.get(timeout=0.5)
        if f is None: break
        got.append(f)
    print("decoded frames:", len(got), "each bytes:", len(got[0]) if got else 0, "expected", 480*270*3)
    # sanity: middle frame not all-black
    if got:
        import statistics
        mid = got[len(got)//2]
        print("mid frame mean byte:", round(sum(mid[:3000])/3000, 1))
    dec.close()
