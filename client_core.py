"""Client side: connecting to a remote computer, screen, file transfer, clipboard. No UI dependency."""
import os
import socket
import threading
import time

from .common import (CHUNK, CLIENT_MAX_MSG, DEAD_AFTER, PROTO_VERSION, Channel, ProtocolError, auth_mac, derive_key, jload, tr,
                     log_error, pack_chunk, safe_join, set_keepalive, unique_path, unpack_chunk, walk_paths)
from .frames import ACK, VIDEO_HDR, unpack_frame

_tr_ = tr                      # alias: many functions here use a local variable named "tr" (a Transfer)


class ConnectError(Exception):
    def __init__(self, code, msg):
        super().__init__(msg)
        self.code = code
        self.msg = msg


class Cancelled(Exception):
    pass


def rejected(d, phone=False):
    """6.2: show a rejection by its code in THIS computer's language (the remote's text may be in another language)."""
    from .common import tr
    code = d.get("code", "error") if isinstance(d, dict) else "error"
    dev_az, dev_en = ("telefon", "phone") if phone else ("kompüter", "computer")
    known = {
        "busy": (f"Qarşı {dev_az} hazırda başqa bağlantıdadır.", f"The other {dev_en} is busy with another connection."),
        "rejected": ("Qarşı tərəf qoşulmanı rədd etdi.", "The other side declined the connection."),
        "bad_pw": ("Şifrə səhvdir.", "Wrong password."),
        "no_pw": (f"Qarşı {dev_az}də hələ şifrə təyin edilməyib." if not phone else "Qarşı telefonda hələ şifrə təyin edilməyib.",
                  f"No password has been set on the other {dev_en} yet."),
        "blocked": ("Çox səhv cəhd edildi. Bir neçə dəqiqə sonra yenidən yoxla.", "Too many wrong attempts. Try again in a few minutes."),
        "tls_required": (f"Qarşı {dev_az} yalnız şifrəli (TLS) qoşulma qəbul edir. Proqramını yenilə.",
                         f"The other {dev_en} only accepts encrypted (TLS) connections. Update your app."),
        "old_client": ("Sənin SamirBeam-un köhnədir — öz proqramını yenilə.", "Your SamirBeam is outdated — update it."),
        "kicked": ("Qarşı tərəf bağlantını kəsdi.", "The other side ended the connection."),
    }
    if code in known:
        return ConnectError(code, tr(*known[code]))
    msg = d.get("msg") if isinstance(d, dict) else None
    return ConnectError(code, msg or tr("Qoşulma rədd edildi.", "Connection refused."))


class ClientHandlers:
    """The UI overrides these. All are called from the network thread."""

    def frame(self, fw, fh, patches): pass      # patches: [(x, y, jpeg), ...]  (JPEG mode)
    def video(self, w, h, rgb): pass            # full RGB frame (H.264 mode)
    def stats(self, data): pass
    def resized(self, info): pass
    def clipboard(self, text): pass
    def listing(self, data): pass
    def audio(self, pkt): pass                  # sound from the phone (ADPCM)
    def closed(self): pass


class Transfer:
    def __init__(self, kind, tid, on_progress=None, on_done=None):
        self.kind = kind          # "up" or "down"
        self.tid = tid
        self.total = 0
        self.done = 0
        self.count = 0            # total file count
        self.ok_count = 0
        self.current = ""
        self.errors = []
        self.folder = None
        self.cancelled = False
        self.finished = False
        self.on_progress = on_progress
        self.on_done = on_done
        self._last = 0.0

    @property
    def percent(self):
        return 100.0 if not self.total else min(100.0, self.done * 100.0 / self.total)

    def progress(self, force=False):
        now = time.time()
        if self.on_progress and (force or now - self._last >= 0.2):
            self._last = now
            try:
                self.on_progress(self)
            except Exception:
                pass

    def finish(self):
        if self.finished:
            return
        self.finished = True
        self.progress(force=True)
        if self.on_done:
            try:
                self.on_done(self)
            except Exception:
                pass


# Reasons for being offline (shown on the card and in the "Why offline?" window)
REASONS = {
    "refused": ("Port bağlıdır",
                "Qarşı kompüter cavab verir, amma bu portda heç nə dinləmir.\n\n"
                "• Qarşıda SamirBeam açıq deyil, və ya\n"
                "• \"Uzaqdan girişə icazə\" BAĞLI-dır, və ya\n"
                "• Sol paneldə qırmızı \"Port açıla bilmədi\" yazılıb (SamirBeam-ın başqa nüsxəsi və ya\n"
                "  başqa proqram (VNC) bu portu tutub — Task Manager-də bağla), və ya\n"
                "• Port fərqlidir (Ayarlarda port 5900 olmalıdır)."),
    "timeout": ("Cavab yoxdur",
                "Qarşı kompüter heç cavab vermir.\n\n"
                "• Kompüter sönülü və ya yuxu rejimindədir, ya da interneti kəsilib.\n"
                "• Qarşıda SamirBeam bağlanıb.\n"
                "• Qarşı kompüterdə Tailscale qoşulmayıb (ikonda \"Connected\" olmalıdır).\n"
                "• Qarşı kompüterdə Windows Firewall SamirBeam-ı bloklayır — orada SamirBeam-ı\n"
                "  yenidən aç və Firewall soruşanda \"Bəli/Allow\" bas."),
    "unreachable": ("Şəbəkə tapılmır",
                    "Bu ünvana yol yoxdur.\n\n"
                    "• BU kompüterdə Tailscale qoşulmayıb və ya fərqli hesabdadır.\n"
                    "• IP səhv yazılıb (Tailscale IP-si 100. ilə başlayır)."),
    "old": ("Köhnə versiya",
            "Qarşıda SamirBeam-un köhnə versiyası işləyir.\n\n"
            "• Qarşıda da yeni zip-i çıxarıb QURASDIR.bat-ı işə sal.\n"
            "• Köhnə SamirBeam açıqdırsa (saatın yanındakı ikon), onu bağla."),
    "other": ("Başqa proqram",
              "Bu portda SamirBeam yox, başqa proqram işləyir. Port nömrəsini yoxla."),
}
REASONS_EN = {
    "refused": ("Port closed",
                "The other computer answers, but nothing is listening on this port.\n\n"
                "• SamirBeam isn't running there, or\n"
                "• \"Allow remote access\" is OFF, or\n"
                "• The left panel shows a red \"Port couldn't be opened\" (another copy of SamirBeam or\n"
                "  another program (VNC) holds the port — close it in Task Manager), or\n"
                "• The port is different (it should be 5900 in Settings)."),
    "timeout": ("No reply",
                "The other computer doesn't answer at all.\n\n"
                "• The computer is off or asleep, or lost its internet.\n"
                "• SamirBeam was closed there.\n"
                "• Tailscale isn't connected on the other computer (the icon should say \"Connected\").\n"
                "• Windows Firewall on the other computer blocks SamirBeam — reopen SamirBeam there\n"
                "  and click \"Allow\" when the Firewall asks."),
    "unreachable": ("Network not found",
                    "There's no route to this address.\n\n"
                    "• Tailscale isn't connected on THIS computer or is on another account.\n"
                    "• The IP is wrong (Tailscale IPs start with 100.)."),
    "old": ("Old version",
            "An old version of SamirBeam is running there.\n\n"
            "• Extract the new zip there too and run QURASDIR.bat.\n"
            "• If an old SamirBeam is open (icon next to the clock), close it."),
    "other": ("Another program",
              "Not SamirBeam but another program is running on this port. Check the port number."),
}

# Wire token: hosts (PC and phone) send this exact text as the error of a cancelled transfer.
# Kept as-is for compatibility with older versions — don't translate.
CANCELLED_ERR = "ləğv edildi"


def reason_info(key):
    """6.2: (title, text) of an offline reason in the current language."""
    from .common import _LANG
    table = REASONS_EN if _LANG[0] == "en" else REASONS
    return table.get(key, table["timeout"])


def _open_sock(host, port, timeout, use_tls=True):
    """TCP + (optional) TLS. Returns (sock, is_tls); falls back to plain text if TLS fails."""
    s = socket.create_connection((host, port), timeout=timeout)
    set_keepalive(s)                              # detect a dead connection within ~20 s (the Windows default was 2 hours)
    if use_tls:
        from . import tls as _tls
        for attempt in range(2):                  # try TLS twice (a transient error shouldn't drop us to plain text)
            try:
                return _tls.wrap_client(s), True
            except Exception:
                try:
                    s.close()
                except Exception:
                    pass
                s = socket.create_connection((host, port), timeout=timeout)
                set_keepalive(s)
    return s, False


# ------------------------------------------------------------ 5.7: drop / connect-failure reason (bilingual)
def error_key(ex):
    """Reason key from an exception: refused / timeout / unreachable / reset / closed / old / busy / rejected /
    password / other."""
    if isinstance(ex, ConnectError):
        code = getattr(ex, "code", "") or ""
        if code in ("old_client", "proto"):
            return "old"
        if code in ("busy", "rejected", "bad_pw", "no_pw", "blocked", "tls_required", "locked"):
            return {"bad_pw": "password", "no_pw": "password"}.get(code, code)
        return "other"
    if isinstance(ex, ConnectionRefusedError):
        return "refused"
    if isinstance(ex, (socket.timeout, TimeoutError)):
        return "timeout"
    if isinstance(ex, socket.gaierror):
        return "unreachable"
    if isinstance(ex, (ConnectionResetError, ConnectionAbortedError, BrokenPipeError)):
        return "reset"
    if isinstance(ex, ConnectionError):
        return "closed"
    if isinstance(ex, OSError):
        code = getattr(ex, "winerror", None) or ex.errno
        if code in (10051, 10065, 101, 113):
            return "unreachable"
        if code in (10061, 111):
            return "refused"
        if code in (10054, 104):
            return "reset"
        return "timeout"
    return "other"


def reason_text(key, phone, tr):
    """(title, explanation) — reasons for a phone if the remote is a phone, for a computer if it's a computer."""
    dev_en = "phone" if phone else "computer"
    gen, loc, nom = ("Telefonun", "Telefonda", "Telefon") if phone else ("Qarşı kompüterin", "Qarşı kompüterdə",
                                                                         "Qarşı kompüter")
    if key == "refused":
        if phone:
            return (tr("Port bağlıdır", "Port closed"),
                    tr("• Telefonda SamirBeam bağlanıb və ya «Uzaqdan girişə icazə ver» söndürülüb.\n"
                       "• Telefon kilidlənib və ekran paylaşımı dayanıb — telefonu açıb paylaşımı yenidən başlat.",
                       "• SamirBeam was closed on the phone or «Allow remote access» was turned off.\n"
                       "• The phone was locked and screen sharing stopped — unlock it and start sharing again."))
        return (tr("Port bağlıdır", "Port closed"),
                tr("• Qarşı kompüterdə SamirBeam bağlanıb və ya «Uzaqdan girişə icazə» söndürülüb.\n"
                   "• Port fərqlidir (5900 olmalıdır).",
                   "• SamirBeam was closed on the other computer or «Allow remote access» is off.\n"
                   "• The port is different (should be 5900)."))
    if key == "timeout":
        if phone:
            return (tr("Cavab yoxdur", "No reply"),
                    tr("• Telefon sönüb, yuxuya gedib və ya interneti kəsilib.\n"
                       "• Telefonda Tailscale (VPN) qoşulmayıb.\n"
                       "• Telefonun interneti dəyişdi (Wi-Fi ↔ mobil) — bir neçə saniyə gözlə.",
                       "• The phone is off, asleep, or lost its internet.\n"
                       "• Tailscale (VPN) isn't connected on the phone.\n"
                       "• The phone switched networks (Wi-Fi ↔ mobile) — wait a few seconds."))
        return (tr("Cavab yoxdur", "No reply"),
                tr("• Qarşı kompüter sönüb, yuxuya gedib və ya interneti kəsilib.\n"
                   "• Orada Tailscale qoşulmayıb.",
                   "• The other computer is off, asleep, or lost its internet.\n"
                   "• Tailscale isn't connected there."))
    if key == "unreachable":
        return (tr("Şəbəkə tapılmır", "Network not found"),
                tr("• BU kompüterdə Tailscale qoşulmayıb və ya başqa hesabdadır.\n"
                   "• Bu kompüterin interneti yoxdur.",
                   "• Tailscale isn't connected on THIS computer or is on another account.\n"
                   "• This computer has no internet."))
    if key == "reset":
        return (tr("Bağlantı qəfil qırıldı", "Connection reset"),
                tr(f"• {gen} interneti dəyişdi və ya bir anlıq kəsildi.\n"
                   f"• {loc} SamirBeam yenidən başladı.",
                   f"• The {dev_en}'s network changed or dropped for a moment.\n"
                   f"• SamirBeam restarted on the {dev_en}."))
    if key == "closed" and phone:
        return (tr("Telefon bağlantını bağladı", "The phone closed the connection"),
                tr("• Telefon kilidləndi və ekran paylaşımı dayandı — telefonu aç, paylaşımı yenidən başlat.\n"
                   "• Telefonda SamirBeam bağlandı və ya paylaşım dayandırıldı.",
                   "• The phone was locked and screen sharing stopped — unlock it and start sharing again.\n"
                   "• SamirBeam was closed or sharing was stopped on the phone."))
    if key == "closed":
        return (tr("Qarşı tərəf bağlantını bağladı", "The other side closed the connection"),
                tr(f"• {loc} SamirBeam bağlandı və ya paylaşım dayandırıldı.",
                   f"• SamirBeam was closed or sharing was stopped on the {dev_en}."))
    if key == "dead":
        return (tr("Cavab gəlmədi (bağlantı dondu)", "No reply (connection froze)"),
                tr(f"• {gen} interneti zəifləyib və ya kəsilib.\n"
                   f"• {nom} yuxuya gedib.",
                   f"• The {dev_en}'s internet got weak or dropped.\n"
                   f"• The {dev_en} went to sleep."))
    if key == "busy":
        return (tr("Məşğuldur", "Busy"), tr("• Qarşı tərəf hazırda başqa bağlantıdadır.",
                                             "• The other side is in another session."))
    if key == "rejected":
        return (tr("Rədd edildi", "Declined"), tr("• Qarşı tərəf qoşulmanı rədd etdi.",
                                                   "• The other side declined the connection."))
    if key == "password":
        return (tr("Şifrə lazımdır", "Password needed"),
                tr("• Saxlanmış şifrə yoxdur və ya dəyişib — pəncərəni bağlayıb yenidən qoşul və şifrəni yaz.",
                   "• No saved password or it changed — close this window, reconnect and enter the password."))
    if key == "old":
        return (tr("Köhnə versiya", "Old version"), tr("• Qarşı tərəfdə SamirBeam-u yenilə.",
                                                        "• Update SamirBeam on the other side."))
    if key in ("blocked", "tls_required", "locked"):
        return (tr("Qəbul edilmədi", "Not accepted"),
                tr("• Qarşı tərəf bu qoşulmanı indi qəbul etmir.", "• The other side doesn't accept this connection now."))
    return (tr("Bağlantı kəsildi", "Disconnected"), "")


def probe(host, port, timeout=2.5):
    """(state, reason, info): state "online"/"busy"/"offline"; reason is a REASONS key."""
    try:
        s, _ = _open_sock(host, port, timeout, True)
    except ConnectionRefusedError:
        return "offline", "refused", None
    except (socket.timeout, TimeoutError):
        return "offline", "timeout", None
    except socket.gaierror:
        return "offline", "unreachable", None
    except OSError as ex:
        code = getattr(ex, "winerror", None) or ex.errno
        if code in (10051, 10065, 101, 113):          # no route to the network/host
            return "offline", "unreachable", None
        if code in (10061, 111):
            return "offline", "refused", None
        return "offline", "timeout", None
    ch = Channel(s, 65536)
    try:
        ch.settimeout(timeout)
        try:
            kind, data = ch.recv()
        except (socket.timeout, TimeoutError):
            return "offline", "other", None
        if kind != b"N":
            return "offline", "other", None
        try:
            hello = jload(data)
        except ValueError:
            return "offline", "old", None
        if not isinstance(hello, dict) or hello.get("v", 1) < PROTO_VERSION:
            return "offline", "old", None
        ch.send(b"P")
        kind, data = ch.recv()
        if kind != b"p":
            return "offline", "other", None
        info = jload(data)
        return ("busy" if info.get("busy") else "online"), None, info
    except Exception:
        return "offline", "other", None
    finally:
        ch.close()


def ping(host, port, timeout=2.5):
    """Returns {"name", "busy"} if the computer is online, otherwise None."""
    state, _reason, info = probe(host, port, timeout)
    return info if state != "offline" else None


# Devices where H.264 doesn't work — only JPEG is requested on later connections.
# 4.8: stored on disk (so it doesn't try and drop every time the program restarts), retried after 3 days.
NO_H264_TTL = 3 * 24 * 3600


class _NoH264:
    def __init__(self):
        self.path = None
        self.data = {}
        self.lock = threading.Lock()

    def _load(self):
        if self.path is not None:
            return
        from .common import APP_DIR
        import json
        self.path = os.path.join(APP_DIR, "no_h264.json")
        try:
            with open(self.path, encoding="utf-8") as f:
                self.data = {k: float(v) for k, v in json.load(f).items()}
        except Exception:
            self.data = {}

    @staticmethod
    def _key(item):
        return f"{item[0]}:{item[1]}"

    def __contains__(self, item):
        with self.lock:
            self._load()
            t = self.data.get(self._key(item))
            return t is not None and time.time() - t < NO_H264_TTL

    def add(self, item):
        import json
        with self.lock:
            self._load()
            now = time.time()
            self.data = {k: v for k, v in self.data.items() if now - v < NO_H264_TTL}
            self.data[self._key(item)] = now
            try:
                os.makedirs(os.path.dirname(self.path), exist_ok=True)
                with open(self.path, "w", encoding="utf-8") as f:
                    json.dump(self.data, f)
            except OSError:
                pass


NO_H264 = _NoH264()
H264_FAIL_LIMIT = 8          # this many consecutive decode errors → switch to JPEG
H264_NOFRAME_LIMIT = 120     # this many packets with no decoded frame → switch to JPEG
DEC_REOPEN_LIMIT = 4         # if the decoder (ffmpeg) dies this many times a minute → switch to JPEG

# Stall detector (4.7)
STALL_AFTER = 3.0            # if no frame arrives this many seconds after a click/key — "nudge" (restart the stream)
NUDGE_EVERY = 8.0            # at least this many seconds between two "nudges"
RX_FLOW_BYTES = 24 * 1024    # 6.2: if more bytes than this arrived in the last 3 s the stream works (it's just slow)
RECONNECT_AFTER_NUDGE = 6.0  # if no frame comes even after a nudge and the host reports 0 fps → reconnect
ALT_PRESET = {"low": "medium"}   # temporary quality used for nudging (others → "low")


class ClientSession:
    def __init__(self, host, port, handlers=None, use_tls=True):
        self.host = host
        self.port = port
        self.use_tls = use_tls
        self.tls = False
        self.h = handlers or ClientHandlers()
        self.ch = None
        self.hello = {}
        self.info = {}
        self.alive = False
        self._ids = 0
        self._ids_lock = threading.Lock()
        self.downloads = {}       # req -> Transfer
        self.down_files = {}      # fid -> dict
        self.uploads = {}         # batch -> (Transfer, Event)
        self.rx_bytes = 0
        self.upload_lock = threading.Lock()
        self._vdec = None
        self._vsize = None
        self._vfails = 0
        self._vnoframe = 0
        self._vgot = False
        self.last_pw = None           # memory only: for automatic reconnect
        self.fallback_jpeg = False    # True → the connection was closed to switch to JPEG
        # --- stall detector ---
        self.cur_preset = "auto"      # last quality sent (to restore after a nudge)
        self.cur_view = None
        self.last_frame = 0.0         # when the last frame (F or M) arrived
        self.last_input = 0.0         # last click / key / phone command
        self.last_nudge = 0.0
        self.last_host_fps = None     # the host's latest stats
        self.last_cap_err = 0         # 6.2: screen capture error on the host (lock screen/UAC)
        self._rx_hist = []            # 6.2: (time, total bytes) — is the stream flowing
        self.stall_reason = None      # "dead" / "stalled" — why we closed (for the UI)
        self.nudges = 0
        self.bad_msgs = 0             # 6.2
        self._dec_reopens = []

    def _next_id(self):
        with self._ids_lock:
            self._ids += 1
            return self._ids

    # ------------------------------------------------ connect
    def open(self, get_password, client_name, on_waiting=None, timeout=10):
        """get_password(hello) -> password or None (cancel). Returns the screen info on success."""
        s, self.tls = _open_sock(self.host, self.port, timeout, self.use_tls)
        ch = Channel(s, CLIENT_MAX_MSG)
        try:
            ch.settimeout(timeout)
            kind, data = ch.recv()
            if kind == b"X":                       # the remote rejected immediately (e.g. TLS only)
                try:
                    d = jload(data)
                except ValueError:
                    d = {}
                raise rejected(d)
            if kind != b"N":
                raise ConnectError("proto", tr("Bu SamirBeam serveri deyil.", "This is not a SamirBeam server."))
            try:
                hello = self.hello = jload(data)
            except ValueError:
                hello = {}
            if not isinstance(hello, dict) or hello.get("v", 1) < PROTO_VERSION:
                raise ConnectError("proto", tr("Qarşı tərəfdə köhnə versiya var. Onu da yenilə.",
                                               "The other side has an old version. Update it too."))
            mac = ""
            if hello.get("need_pw"):
                ch.settimeout(None)
                pw = get_password(hello)
                if pw is None:
                    raise Cancelled()
                self.last_pw = pw
                key = derive_key(pw, bytes.fromhex(hello.get("salt", "")))
                mac = auth_mac(key, bytes.fromhex(hello["nonce"]))
            ch.settimeout(timeout)
            ch.send(b"A", {"mac": mac, "name": client_name, "v": PROTO_VERSION, "dec": self._decoders()})
            kind, data = ch.recv()
            if kind == b"Q":                       # waiting for the remote's approval
                if on_waiting:
                    on_waiting()
                ch.settimeout(75)
                kind, data = ch.recv()
            if kind == b"X":
                d = jload(data)
                raise rejected(d, bool(self.hello.get("phone")) if isinstance(self.hello, dict) else False)
            if kind != b"H":
                raise ConnectError("proto", tr("Gözlənilməz cavab.", "Unexpected reply."))
            self.info = jload(data)
            ch.settimeout(None)
        except BaseException:
            ch.close()
            raise
        self.ch = ch
        self.alive = True
        self.last_frame = time.time()
        t = threading.Thread(target=self._recv_loop, daemon=True, name="client-recv")
        ch.reader = t
        t.start()
        threading.Thread(target=self._watchdog, daemon=True, name="client-watchdog").start()
        return self.info

    # ------------------------------------------------ stall detector (4.7)
    def since_rx(self):
        ch = self.ch
        return ch.idle() if ch else 0.0

    def _watchdog(self):
        """Both hosts (PC 4.x and the phone APK) send stats ("S") every second.
        1) Nothing arrives → the connection is dead (half-open TCP: Wi-Fi/mobile changed, Tailscale relay
           changed, the phone went to sleep). The window used to freeze FOREVER at "0 fps 0 KB/s".
           Now we close it → automatic reconnect kicks in.
        2) Stats arrive but no frame after a click → the host's video encoder is stuck
           (in APK 5.1 the encoder never restarted after an error). We "nudge" the stream (change the quality
           for a moment and change it back → the host restarts the encoder). If that fails too → reconnect."""
        tick = 0
        while self.alive:
            time.sleep(1.0)
            if not self.alive:
                return
            tick += 1
            if tick % 3 == 0:
                # 5.0: "I'm here" — the phone (APK 5.4+) uses it to keep the screen on, and when the PC disappears
                # returns to normal within 20 s; the PC host also catches a dead client. Older versions ignore it.
                self.send(b"E", {"t": "ping"})
            try:
                if self.since_rx() > DEAD_AFTER:
                    self._give_up("dead", f"nothing received for {DEAD_AFTER:.0f} s — connection is dead")
                    return
                self._check_stall()
            except Exception as ex:
                log_error(f"watchdog: {ex!r}")

    def _rx_flowing(self):
        """6.2: has a good amount of data arrived in the last ~3 s (a large frame in transit — weak internet, but WORKING)?"""
        ch = self.ch
        now = time.time()
        tot = ch.rx_total if ch else 0
        hist = self._rx_hist
        hist.append((now, tot))
        while hist and now - hist[0][0] > STALL_AFTER:
            hist.pop(0)
        return len(hist) > 1 and tot - hist[0][1] > RX_FLOW_BYTES

    def _check_stall(self):
        now = time.time()
        flowing = self._rx_flowing()
        li, lf = self.last_input, self.last_frame
        if li <= lf or now - li < STALL_AFTER or now - lf < STALL_AFTER:
            return                                  # a frame arrived after the click, or it's still too early
        if now - li > 60:
            return                                  # old click — the user has left
        if flowing:
            return                                  # 6.2: a frame is in transit (slow internet) — NO nudge/drop
        if self.last_cap_err:
            return                                  # 6.2: the host can't capture its screen (lock screen/UAC) — reconnecting won't help
        if self.last_nudge > li and now - self.last_nudge >= RECONNECT_AFTER_NUDGE:
            # 6.2: only for a PHONE host (the APK video encoder can get stuck). A computer host sends no frames
            # when the screen doesn't change — that's normal; PC→PC connections used to drop often because of this.
            if self.info.get("phone") and self.last_host_fps in (0, 0.0, None):
                self._give_up("stalled", "still no frame after a nudge — reconnecting")
                return
            if now - self.last_nudge < NUDGE_EVERY:
                return
        if now - self.last_nudge < NUDGE_EVERY:
            return
        self.nudge()

    def nudge(self):
        """Force the host to restart the stream (works with old APK/PC versions too)."""
        self.last_nudge = time.time()
        self.nudges += 1
        cur = self.cur_preset or "auto"
        alt = ALT_PRESET.get(cur, "low")
        if not self.info.get("phone"):
            # 6.2: computer host: re-sending the same quality is enough (the host sends a fresh full frame).
            # The quality used to be changed and restored → TWO full frames → the line clogged on weak internet.
            self.send(b"E", {"t": "cfg", "preset": cur})
            return
        log_error(f"Stream stalled ({self.host}) — nudge #{self.nudges} ({cur}→{alt}→{cur})")
        if not self.send(b"E", {"t": "cfg", "preset": alt}):
            return

        def back():
            time.sleep(0.8)                         # let the host loop see the change (the phone checks every ~200 ms)
            if self.alive:
                self.send(b"E", {"t": "cfg", "preset": cur})
        threading.Thread(target=back, daemon=True).start()

    def request_keyframe(self):
        """Ask the host for a fresh full frame (cfg → the host 'forces' one)."""
        if self.cur_view:
            return self.send(b"E", {"t": "cfg", "view": list(self.cur_view)})
        return self.send(b"E", {"t": "cfg", "preset": self.cur_preset or "auto"})

    def _give_up(self, reason, text):
        self.stall_reason = reason
        log_error(f"{self.host}: {text}")
        try:
            self.ch.close()                         # the recv loop ends → h.closed() → automatic reconnect
        except Exception:
            pass

    def _decoders(self):
        """Tell the phone which video formats we accept."""
        if (self.host, self.port) in NO_H264:
            return ["jpeg"]
        try:
            from .h264_decode import h264_available
            if h264_available():
                return ["h264", "jpeg"]
        except Exception:
            pass
        return ["jpeg"]

    def _switch_to_jpeg(self):
        """H.264 doesn't work — remember the device and close the connection; the automatic reconnect will ask for JPEG."""
        if self.fallback_jpeg:
            return
        self.fallback_jpeg = True
        NO_H264.add((self.host, self.port))
        try:
            self.ch.close()
        except Exception:
            pass

    def close(self):
        self.alive = False
        if self.ch:
            self.ch.close()
        if self._vdec is not None:
            try:
                self._vdec.close()
            except Exception:
                pass
            self._vdec = None

    def _on_video(self, data):
        seq, flags, w, h = VIDEO_HDR.unpack_from(data, 0)
        au = data[VIDEO_HDR.size:]
        self.rx_bytes += len(data)
        try:
            if self._vdec is None or self._vsize != (w, h):
                if self._vdec is not None:
                    try:
                        self._vdec.close()
                    except Exception:
                        pass
                from .h264_decode import open_decoder
                self._vdec = open_decoder(w, h)
                self._vsize = (w, h)
            if getattr(self._vdec, "alive", True) is False:
                self._reopen_decoder(w, h)          # the ffmpeg process died — the picture used to freeze forever
            self._vdec.feed(au)
            got = False
            while True:
                rgb = self._vdec.get(timeout=0.0)
                if rgb is None:
                    break
                got = True
                self.h.video(w, h, rgb)
            self._vfails = 0
            if got:
                self._vgot = True
                self._vnoframe = 0
                self.last_frame = time.time()
            elif not self._vgot:
                self._vnoframe += 1
                if getattr(self._vdec, "kind", "") == "pyav" and self._vnoframe >= 30:
                    # PyAV produced no frames from this stream — switch to ffmpeg, not JPEG
                    from . import h264_decode as _hd
                    _hd.PYAV_BAD = True
                    log_error("PyAV produced no frames — switching to the ffmpeg decoder")
                    self._reopen_decoder(w, h)
                    self._vnoframe = 0
                elif self._vnoframe >= H264_NOFRAME_LIMIT:
                    self._switch_to_jpeg()
        except Exception:
            self._vfails += 1
            if self._vfails >= H264_FAIL_LIMIT:
                self._switch_to_jpeg()
        finally:
            self.send(b"a", ACK.pack(seq))

    def _reopen_decoder(self, w, h):
        now = time.time()
        self._dec_reopens = [t for t in self._dec_reopens if now - t < 60] + [now]
        if len(self._dec_reopens) > DEC_REOPEN_LIMIT:
            log_error("H.264 decoder died repeatedly — switching to JPEG")
            self._switch_to_jpeg()
            raise RuntimeError("decoder keeps dying")
        log_error("Reopening the H.264 decoder")
        try:
            self._vdec.close()
        except Exception:
            pass
        from .h264_decode import open_decoder
        self._vdec = open_decoder(w, h)
        self._vsize = (w, h)
        self.request_keyframe()                     # a new decoder won't output a picture without a key frame (IDR)

    def send(self, kind, payload=None):
        if not self.alive:
            return False
        try:
            self.ch.send(kind, payload)
            return True
        except Exception:
            self.alive = False
            return False

    INPUT_EVENTS = ("down", "up", "kd", "ku", "scroll", "phone")

    def event(self, ev):
        t = ev.get("t")
        if t == "cfg":
            if "preset" in ev:
                self.cur_preset = ev["preset"]
            if "view" in ev:
                self.cur_view = tuple(ev["view"])
        elif t in self.INPUT_EVENTS and self.last_input <= self.last_frame:
            self.last_input = time.time()           # only the "FIRST click after a frame arrived" — starts the wait
        return self.send(b"E", ev)

    def send_clipboard(self, text):
        return self.send(b"C", text)

    def request_list(self, path):
        rid = self._next_id()
        self.send(b"L", {"req": rid, "path": path})
        return rid

    # ------------------------------------------------ receive loop
    def _recv_loop(self):
        try:
            while True:
                kind, data = self.ch.recv()
                try:
                    if kind == b"F":
                        seq, fw, fh, patches = unpack_frame(data)
                        self.rx_bytes += len(data)
                        self.last_frame = time.time()
                        try:
                            self.h.frame(fw, fh, patches)
                        finally:
                            self.send(b"a", ACK.pack(seq))     # you may send the next frame
                    elif kind == b"S":
                        st = jload(data)
                        if isinstance(st, dict):
                            self.last_host_fps = st.get("fps")
                            self.last_cap_err = st.get("cap_err") or 0      # 6.2: the host can't capture its screen (lock/UAC)
                        self.h.stats(st)
                    elif kind == b"d":
                        fid, chunk = unpack_chunk(data)
                        self._dl_chunk(fid, chunk)
                    elif kind == b"R":
                        d = jload(data)
                        if d.get("codec_fail"):          # the phone's H.264 encoder didn't start
                            self._switch_to_jpeg()
                            continue
                        self.info.update(d)
                        self.h.resized(self.info)
                    elif kind == b"C":
                        self.h.clipboard(data.decode("utf-8", "replace"))
                    elif kind == b"M":
                        self._on_video(data)
                    elif kind == b"O":
                        self.h.audio(data)
                    elif kind == b"l":
                        self.h.listing(jload(data))
                    elif kind == b"T":
                        d = jload(data)
                        tr = self.downloads.get(d.get("req"))
                        if tr:
                            tr.total, tr.count = d.get("total", 0), d.get("count", 0)
                            tr.progress(force=True)
                    elif kind == b"D":
                        self._dl_begin(jload(data))
                    elif kind == b"W":
                        self._dl_end(jload(data))
                    elif kind == b"Z":
                        self._dl_done(jload(data))
                    elif kind == b"X":                   # 5.2: the remote disconnected on purpose — don't auto-reconnect
                        try:
                            d = jload(data)
                        except ValueError:
                            d = {}
                        self.kicked = d.get("msg") or _tr_("Qarşı tərəf bağlantını kəsdi.", "The other side ended the connection.")
                        break
                    elif kind == b"Y":
                        d = jload(data)
                        item = self.uploads.get(d.get("batch"))
                        if item:
                            tr, ev = item
                            tr.ok_count = d.get("count", 0)
                            tr.folder = d.get("folder")
                            tr.errors.extend(d.get("errors") or [])
                            ev.set()
                except ProtocolError:
                    raise                            # corrupted stream — the session ends
                except Exception as hex_:
                    # 6.2: an error while handling one message (frame/file/UI) must NOT drop the whole connection
                    self.bad_msgs += 1
                    if self.bad_msgs <= 5:
                        log_error(f"{self.host}: message error ({kind!r}): {hex_!r}")
        except Exception as ex:
            self.end_error = ex               # 5.7: why it dropped — so the UI can show the reason
            if self.alive:                    # 6.2: if the user didn't close it themselves — write the reason to error.log
                log_error(f"Client connection ended ({self.host}): {ex!r}, reason={self.stall_reason}, "
                          f"{self.since_rx():.1f} s since the last message")
        self.alive = False
        try:
            self.ch.reader_exit()            # now it's safe to close the socket
        except Exception:
            pass
        for fd in list(self.down_files.values()):
            self._dl_discard(fd)
        self.down_files.clear()
        for tr in list(self.downloads.values()):
            if not tr.finished:
                tr.errors.append(_tr_("bağlantı kəsildi", "connection lost"))
                tr.finish()
        for _tr, ev in list(self.uploads.values()):
            ev.set()
        self.h.closed()

    # ------------------------------------------------ download (remote → here)
    def download(self, paths, dest_dir, on_progress=None, on_done=None):
        rid = self._next_id()
        tr = Transfer("down", rid, on_progress, on_done)
        tr.folder = dest_dir
        self.downloads[rid] = tr
        if not self.send(b"G", {"req": rid, "paths": list(paths)}):
            tr.errors.append(_tr_("bağlantı yoxdur", "not connected"))
            tr.finish()
        return tr

    def cancel(self, tr):
        tr.cancelled = True
        if tr.kind == "down":
            self.send(b"K", {"req": tr.tid})

    def _dl_begin(self, d):
        tr = self.downloads.get(d.get("req"))
        if not tr:
            return
        fd = {"tr": tr, "rel": d.get("rel"), "size": d.get("size", 0), "got": 0, "fh": None}
        try:
            os.makedirs(tr.folder, exist_ok=True)
            fd["final"] = safe_join(tr.folder, d.get("rel", ""))
            fd["part"] = unique_path(fd["final"] + ".part")
            fd["fh"] = open(fd["part"], "wb")
        except Exception as ex:
            tr.errors.append(f"{d.get('rel')}: {ex}")
        tr.current = d.get("rel", "")
        self.down_files[d.get("fid")] = fd

    def _dl_chunk(self, fid, chunk):
        fd = self.down_files.get(fid)
        if not fd:
            return
        tr = fd["tr"]
        tr.done += len(chunk)
        if fd["fh"]:
            try:
                fd["fh"].write(chunk)
                fd["got"] += len(chunk)
            except Exception as ex:
                tr.errors.append(f"{fd['rel']}: {ex}")
                self._dl_discard(fd)
        tr.progress()

    def _dl_discard(self, fd):
        if fd.get("fh"):
            try:
                fd["fh"].close()
            except Exception:
                pass
            fd["fh"] = None
            try:
                os.remove(fd["part"])
            except Exception:
                pass

    def _dl_end(self, d):
        fd = self.down_files.pop(d.get("fid"), None)
        if not fd:
            return
        tr = fd["tr"]
        if not fd["fh"]:
            return
        if d.get("ok") and fd["got"] == fd["size"]:
            try:
                fd["fh"].close()
                fd["fh"] = None
                os.replace(fd["part"], unique_path(fd["final"]))
                tr.ok_count += 1
                return
            except Exception as ex:
                tr.errors.append(f"{fd['rel']}: {ex}")
        elif d.get("err") and d.get("err") != CANCELLED_ERR:
            tr.errors.append(f"{fd['rel']}: {d.get('err')}")
        self._dl_discard(fd)

    def _dl_done(self, d):
        tr = self.downloads.pop(d.get("req"), None)
        if not tr:
            return
        if d.get("err") and d.get("err") != CANCELLED_ERR:
            tr.errors.append(d["err"])
        tr.finish()

    # ------------------------------------------------ upload (here → remote)
    def upload(self, paths, on_progress=None, on_done=None):
        tr = Transfer("up", self._next_id(), on_progress, on_done)
        threading.Thread(target=self._upload_worker, args=(tr, list(paths)), daemon=True,
                         name="client-upload").start()
        return tr

    def _upload_worker(self, tr, paths):
        with self.upload_lock:                    # one packet at a time
            ev = threading.Event()
            self.uploads[tr.tid] = (tr, ev)
            try:
                items = walk_paths(paths)
                tr.total = sum(s for _, _, s in items)
                tr.count = len(items)
                tr.progress(force=True)
                for path, rel, size in items:
                    if tr.cancelled or not self.alive:
                        break
                    fid = self._next_id()
                    tr.current = rel
                    self.ch.send(b"U", {"fid": fid, "rel": rel, "size": size})
                    sent, cancel = 0, False
                    try:
                        with open(path, "rb") as f:
                            while sent < size:
                                if tr.cancelled:
                                    cancel = True
                                    break
                                chunk = f.read(min(CHUNK, size - sent))
                                if not chunk:
                                    break
                                self.ch.send(b"u", pack_chunk(fid, chunk))
                                sent += len(chunk)
                                tr.done += len(chunk)
                                tr.progress()
                    except OSError as ex:
                        tr.errors.append(f"{rel}: {ex}")
                        cancel = True
                    self.ch.send(b"V", {"fid": fid, "cancel": cancel})
                if self.alive:
                    self.ch.send(b"B", {"batch": tr.tid})
                    if not ev.wait(120):
                        tr.errors.append(_tr_("qarşı tərəf cavab vermədi", "the other side did not answer"))
                else:
                    tr.errors.append(_tr_("bağlantı kəsildi", "connection lost"))
            except Exception as ex:
                tr.errors.append(str(ex))
            finally:
                self.uploads.pop(tr.tid, None)
                tr.finish()
