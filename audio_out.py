"""Plays audio coming from the phone (IMA ADPCM) on the computer.

No extra library needed: plays through Windows' own winmm.dll (ctypes).
If sounddevice is installed it can be used as a fallback.
"""
import array
import queue
import struct
import sys
import threading
import time

_INDEX = (-1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8)
_STEP = (
    7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
    50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
    337, 371, 408, 449, 494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707,
    1878, 2066, 2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845,
    8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767)
_HDR = struct.Struct("!BBIhBH")      # codec, channels, rate, start, index, sample count


def decode(pkt):
    """Packet → (rate, channels, PCM16 bytes). None if not recognized."""
    if len(pkt) < _HDR.size:
        return None
    codec, ch, rate, pred, idx, n = _HDR.unpack_from(pkt)
    if codec != 1 or not 8000 <= rate <= 96000:
        return None
    data = pkt[_HDR.size:]
    out = array.array("h", bytes(n * 2))
    step_t, index_t = _STEP, _INDEX
    p, i = pred, idx
    for k in range(n):
        b = data[k >> 1] if (k >> 1) < len(data) else 0
        code = b & 15 if not k & 1 else b >> 4
        step = step_t[i]
        delta = step >> 3
        if code & 4:
            delta += step
        if code & 2:
            delta += step >> 1
        if code & 1:
            delta += step >> 2
        p = p - delta if code & 8 else p + delta
        if p > 32767:
            p = 32767
        elif p < -32768:
            p = -32768
        i += index_t[code]
        if i < 0:
            i = 0
        elif i > 88:
            i = 88
        out[k] = p
    if sys.byteorder == "big":
        out.byteswap()
    return rate, max(1, ch), out.tobytes()


# ---------------------------------------------------------------- Windows winmm
class _WinMM:
    def __init__(self, rate, channels):
        import ctypes
        from ctypes import wintypes
        self.ct = ctypes

        class WAVEFORMATEX(ctypes.Structure):
            _fields_ = [("wFormatTag", wintypes.WORD), ("nChannels", wintypes.WORD),
                        ("nSamplesPerSec", wintypes.DWORD), ("nAvgBytesPerSec", wintypes.DWORD),
                        ("nBlockAlign", wintypes.WORD), ("wBitsPerSample", wintypes.WORD),
                        ("cbSize", wintypes.WORD)]

        class WAVEHDR(ctypes.Structure):
            _fields_ = [("lpData", ctypes.c_void_p), ("dwBufferLength", wintypes.DWORD),
                        ("dwBytesRecorded", wintypes.DWORD), ("dwUser", ctypes.c_size_t),
                        ("dwFlags", wintypes.DWORD), ("dwLoops", wintypes.DWORD),
                        ("lpNext", ctypes.c_void_p), ("reserved", ctypes.c_size_t)]

        self.WAVEHDR = WAVEHDR
        w = self.w = ctypes.WinDLL("winmm")
        HWO = ctypes.c_void_p
        w.waveOutOpen.argtypes = [ctypes.POINTER(HWO), wintypes.UINT, ctypes.POINTER(WAVEFORMATEX),
                                  ctypes.c_size_t, ctypes.c_size_t, wintypes.DWORD]
        w.waveOutPrepareHeader.argtypes = [HWO, ctypes.POINTER(WAVEHDR), wintypes.UINT]
        w.waveOutUnprepareHeader.argtypes = [HWO, ctypes.POINTER(WAVEHDR), wintypes.UINT]
        w.waveOutWrite.argtypes = [HWO, ctypes.POINTER(WAVEHDR), wintypes.UINT]
        w.waveOutReset.argtypes = [HWO]
        w.waveOutClose.argtypes = [HWO]
        for f in (w.waveOutOpen, w.waveOutPrepareHeader, w.waveOutUnprepareHeader, w.waveOutWrite,
                  w.waveOutReset, w.waveOutClose):
            f.restype = wintypes.UINT
        fmt = WAVEFORMATEX(1, channels, rate, rate * channels * 2, channels * 2, 16, 0)
        self.h = HWO()
        res = w.waveOutOpen(ctypes.byref(self.h), 0xFFFFFFFF, ctypes.byref(fmt), 0, 0, 0)
        if res != 0:
            raise OSError(f"waveOutOpen xətası {res}")
        self.bytes_per_sec = rate * channels * 2
        self.pending = []          # [(hdr, buf)]

    def queued_seconds(self):
        self._reap()
        return sum(h.dwBufferLength for h, _ in self.pending) / self.bytes_per_sec

    def _reap(self):
        keep = []
        for h, buf in self.pending:
            if h.dwFlags & 1:      # WHDR_DONE
                self.w.waveOutUnprepareHeader(self.h, self.ct.byref(h), self.ct.sizeof(h))
            else:
                keep.append((h, buf))
        self.pending = keep

    def write(self, pcm):
        self._reap()
        buf = self.ct.create_string_buffer(pcm, len(pcm))
        h = self.WAVEHDR()
        h.lpData = self.ct.addressof(buf)
        h.dwBufferLength = len(pcm)
        self.w.waveOutPrepareHeader(self.h, self.ct.byref(h), self.ct.sizeof(h))
        self.w.waveOutWrite(self.h, self.ct.byref(h), self.ct.sizeof(h))
        self.pending.append((h, buf))

    def close(self):
        try:
            self.w.waveOutReset(self.h)
            time.sleep(0.05)
            self._reap()
            self.w.waveOutClose(self.h)
        except Exception:
            pass


class _SoundDevice:
    def __init__(self, rate, channels):
        import sounddevice as sd   # noqa: fallback
        self.bytes_per_sec = rate * channels * 2
        self.s = sd.RawOutputStream(samplerate=rate, channels=channels, dtype="int16", latency="low")
        self.s.start()

    def queued_seconds(self):
        return 0.0

    def write(self, pcm):
        self.s.write(pcm)

    def close(self):
        try:
            self.s.stop()
            self.s.close()
        except Exception:
            pass


def _open_device(rate, channels):
    errors = []
    if sys.platform == "win32":
        try:
            return _WinMM(rate, channels)
        except Exception as ex:
            errors.append(f"winmm: {ex}")
    try:
        return _SoundDevice(rate, channels)
    except Exception as ex:
        errors.append(f"sounddevice: {ex}")
    raise OSError("; ".join(errors) or "no audio device found")


class AudioPlayer:
    """feed(packet) is called from the network thread; audio plays on its own thread."""
    MAX_LAG = 0.35          # if more latency than this builds up, drop old audio

    def __init__(self):
        self.q = queue.Queue(maxsize=50)
        self.alive = True
        self.error = None
        self.muted = False
        threading.Thread(target=self._loop, daemon=True, name="audio-out").start()

    def feed(self, pkt):
        if self.muted or not self.alive:
            return
        try:
            self.q.put_nowait(pkt)
        except queue.Full:
            try:
                self.q.get_nowait()
                self.q.put_nowait(pkt)
            except queue.Empty:
                pass

    def close(self):
        self.alive = False
        try:
            self.q.put_nowait(None)
        except queue.Full:
            pass

    def _loop(self):
        dev, fmt = None, None
        try:
            while self.alive:
                pkt = self.q.get()
                if pkt is None:
                    break
                r = decode(pkt)
                if not r:
                    continue
                rate, ch, pcm = r
                if fmt != (rate, ch):
                    if dev:
                        dev.close()
                    dev, fmt = _open_device(rate, ch), (rate, ch)
                if dev.queued_seconds() > self.MAX_LAG:
                    continue
                dev.write(pcm)
        except Exception as ex:
            self.error = str(ex)
        finally:
            if dev:
                dev.close()
