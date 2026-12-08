"""Shared parts: protocol, password derivation, path safety, helpers."""
import hashlib
import hmac
import json
import os
import re
import socket
import struct
import threading
import time

APP_NAME = "SamirBeam"
APP_VERSION = "7.2"
PROTO_VERSION = 3
DEFAULT_PORT = 5900
CHUNK = 192 * 1024                 # file chunk size
CLIENT_MAX_MSG = 64 * 1024 * 1024  # maximum message the client accepts
SERVER_MAX_MSG = 1024 * 1024       # maximum message the server accepts
PBKDF2_ROUNDS = 200_000
CLIPBOARD_MAX = 1024 * 1024

APP_DIR = os.path.join(os.environ.get("APPDATA") or os.path.expanduser("~"), "SamirRemote")

# Quality levels: w = max width (0 = original), q = JPEG, sub = 0 → sharp text
PRESETS = {
    "low":    {"w": 1280, "q": 45, "sub": 2, "fps": 12},
    "medium": {"w": 1600, "q": 65, "sub": 2, "fps": 15},
    "high":   {"w": 0,    "q": 80, "sub": 0, "fps": 20},
    "max":    {"w": 0,    "q": 92, "sub": 0, "fps": 20},
}
DEFAULT_PRESET = "auto"       # picks by itself based on the connection (frames.AUTO_LEVELS)

# Access modes
MODE_PASSWORD = "password"   # password only — accepted automatically
MODE_ASK = "ask"             # no password, the remote must press "Allow"
MODE_BOTH = "both"           # password + approval
MODES = {
    MODE_PASSWORD: ("Şifrə ilə (avtomatik qəbul)", "With password (accepted automatically)"),
    MODE_ASK: ("Təsdiq ilə (şifrəsiz, \"İcazə ver\" basılmalıdır)", "With approval (no password, \"Allow\" must be pressed)"),
    MODE_BOTH: ("Şifrə + təsdiq", "Password + approval"),
}


def mode_text(key):
    """6.2: name of an access mode in the current language."""
    return tr(*MODES.get(key, MODES[MODE_PASSWORD]))


# ---------------------------------------------------------------- protokol
class ProtocolError(Exception):
    pass


# Liveness: both hosts (PC and phone) send "S" (stats) every second.
# If nothing arrives for this many seconds the connection is considered "dead" and reconnects automatically.
DEAD_AFTER = 12.0   # 6.2: 9 → 12 s (there can be a pause of a few seconds when the Tailscale path changes; the APK also waits 12 s)


def set_keepalive(sock, idle=10, interval=3, count=4):
    """Detect a dead TCP connection (Wi-Fi changed, phone went to sleep, Tailscale relay changed)
    within ~20 seconds. The Windows default is 2 HOURS — that's why it stayed frozen."""
    try:
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
    except (OSError, AttributeError):
        return
    try:
        if hasattr(socket, "SIO_KEEPALIVE_VALS"):                  # Windows
            sock.ioctl(socket.SIO_KEEPALIVE_VALS, (1, idle * 1000, interval * 1000))
        else:                                                      # Linux / macOS
            if hasattr(socket, "TCP_KEEPIDLE"):
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_KEEPIDLE, idle)
            if hasattr(socket, "TCP_KEEPINTVL"):
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_KEEPINTVL, interval)
            if hasattr(socket, "TCP_KEEPCNT"):
                sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_KEEPCNT, count)
    except (OSError, AttributeError, ValueError):
        pass


def _recv_exact(sock, n):
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(min(n - len(buf), 1 << 20))
        if not chunk:
            raise ConnectionError("connection lost")
        buf += chunk
    return bytes(buf)


def encode_payload(payload):
    if payload is None:
        return b""
    if isinstance(payload, (bytes, bytearray, memoryview)):
        return bytes(payload)
    if isinstance(payload, str):
        return payload.encode("utf-8")
    return json.dumps(payload, ensure_ascii=False).encode("utf-8")


class Channel:
    """One TCP connection; several threads can send on it safely at the same time."""

    def __init__(self, sock, max_msg):
        self.sock = sock
        self.max_msg = max_msg
        self.lock = threading.Lock()
        self.closed = False
        self.reader = None          # the thread reading this channel (if any)
        self._fd_closed = False
        self.last_rx = time.time()  # when the last message arrived (for the liveness check)
        self.rx_total = 0           # 6.2: total bytes received (to tell a slow but working stream from a "stall")
        try:
            sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        except OSError:
            pass

    def send(self, kind, payload=None):
        data = encode_payload(payload)
        hdr = struct.pack("!cI", kind, len(data))
        with self.lock:
            if self.closed:
                raise ConnectionError("connection is closed")
            if len(data) < 65536:
                self.sock.sendall(hdr + data)
            else:
                self.sock.sendall(hdr)
                self.sock.sendall(data)

    def _rx(self, n):
        """Like _recv_exact, but updates the liveness time on every chunk received
        (on weak internet a large frame can take several seconds — that's not "dead")."""
        buf = bytearray()
        while len(buf) < n:
            chunk = self.sock.recv(min(n - len(buf), 1 << 20))
            if not chunk:
                raise ConnectionError("connection lost")
            buf += chunk
            self.rx_total += len(chunk)
            self.last_rx = time.time()
        return bytes(buf)

    def recv(self):
        kind, length = struct.unpack("!cI", self._rx(5))
        if length > self.max_msg:
            raise ProtocolError("message too large")
        data = self._rx(length) if length else b""
        self.last_rx = time.time()
        return kind, data

    def idle(self):
        """Seconds since the last message."""
        return time.time() - self.last_rx

    def settimeout(self, t):
        self.sock.settimeout(t)

    def close(self):
        """Close. Note: we don't release the socket (fd) while the reading thread hasn't finished — otherwise the OS
        gives that fd number to a new connection and the old session's writes/reads land on the NEW connection
        (TLS error or an unencrypted connection on reconnect)."""
        self.closed = True
        try:
            self.sock.shutdown(socket.SHUT_RDWR)     # doesn't release the fd, wakes up a pending recv/send
        except OSError:
            pass
        with self.lock:                              # let an in-flight send() finish
            pass
        r = self.reader
        if r is not None and r is not threading.current_thread() and r.is_alive():
            return                                   # the thread reading the fd will close it itself (reader_exit)
        self._close_fd()

    def reader_exit(self):
        """Called by the reading thread when it exits."""
        self.reader = None
        if self.closed:
            self._close_fd()

    def _close_fd(self):
        with self.lock:
            if self._fd_closed:
                return
            self._fd_closed = True
        try:
            self.sock.close()
        except OSError:
            pass


def jload(data):
    return json.loads(data.decode("utf-8")) if data else {}


def pack_chunk(fid, data):
    return struct.pack("!I", fid) + data


def unpack_chunk(payload):
    if len(payload) < 4:
        raise ProtocolError("bad chunk")
    return struct.unpack("!I", payload[:4])[0], payload[4:]


# ---------------------------------------------------------------- password
def derive_key(password, salt):
    return hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, PBKDF2_ROUNDS)


def auth_mac(key, nonce):
    return hmac.new(key, nonce, hashlib.sha256).hexdigest()


def check_mac(key, nonce, mac_hex):
    try:
        return hmac.compare_digest(auth_mac(key, nonce), str(mac_hex))
    except Exception:
        return False


# ---------------------------------------------------------------- yollar
_BAD_CHARS = re.compile(r'[<>:"|?*\x00-\x1f]')
_RESERVED = {"CON", "PRN", "AUX", "NUL", *(f"COM{i}" for i in range(1, 10)),
             *(f"LPT{i}" for i in range(1, 10))}


def safe_rel_parts(rel):
    """Splits an incoming relative path into safe parts. ValueError if it's unsafe."""
    if not isinstance(rel, str) or not rel or len(rel) > 1024:
        raise ValueError(tr("boş və ya çox uzun ad", "empty or too long name"))
    parts = []
    for raw in rel.replace("\\", "/").split("/"):
        if raw in ("", "."):
            continue
        if raw == "..":
            raise ValueError(tr("'..' qadağandır", "'..' is not allowed"))
        name = _BAD_CHARS.sub("_", raw).rstrip(" .")
        if not name:
            raise ValueError(tr("səhv ad", "invalid name"))
        if name.split(".")[0].upper() in _RESERVED:
            name = "_" + name
        parts.append(name[:200])
    if not parts:
        raise ValueError(tr("səhv ad", "invalid name"))
    return parts


def unique_path(path):
    if not os.path.exists(path):
        return path
    base, ext = os.path.splitext(path)
    i = 2
    while os.path.exists(f"{base} ({i}){ext}"):
        i += 1
    return f"{base} ({i}){ext}"


def safe_join(base, rel):
    """Creates a unique file path inside base (including folders)."""
    parts = safe_rel_parts(rel)
    target = os.path.join(base, *parts)
    base_abs = os.path.abspath(base)
    if os.path.commonpath([base_abs, os.path.abspath(target)]) != base_abs:
        raise ValueError(tr("qovluqdan kənara çıxmaq qadağandır", "leaving the folder is not allowed"))
    os.makedirs(os.path.dirname(target), exist_ok=True)
    return unique_path(target)


def walk_paths(paths):
    """Turns files and folders into a list of (abs_path, rel_name, size)."""
    out = []
    for p in paths:
        p = os.path.abspath(p)
        if os.path.isfile(p):
            out.append((p, os.path.basename(p), os.path.getsize(p)))
        elif os.path.isdir(p):
            root_name = os.path.basename(p.rstrip("\\/")) or "disk"
            for dirpath, dirnames, filenames in os.walk(p):
                dirnames.sort()
                for fn in sorted(filenames):
                    fp = os.path.join(dirpath, fn)
                    try:
                        size = os.path.getsize(fp)
                    except OSError:
                        continue
                    rel = os.path.relpath(fp, p).replace("\\", "/")
                    out.append((fp, f"{root_name}/{rel}", size))
    return out


# ---------------------------------------------------------------- helpers
def fmt_size(n):
    for unit in ("B", "KB", "MB", "GB"):
        if n < 1024 or unit == "GB":
            return f"{n:.0f} {unit}" if unit == "B" else f"{n:.1f} {unit}"
        n /= 1024
    return f"{n:.1f} TB"


def ago(ts):
    if not ts:
        return tr("heç vaxt", "never")
    d = time.time() - ts
    if d < 60:
        return tr("indicə", "just now")
    if d < 3600:
        return tr(f"{int(d // 60)} dəq əvvəl", f"{int(d // 60)} min ago")
    if d < 86400:
        return tr(f"{int(d // 3600)} saat əvvəl", f"{int(d // 3600)} h ago")
    if d < 86400 * 30:
        return tr(f"{int(d // 86400)} gün əvvəl", f"{int(d // 86400)} days ago")
    return time.strftime("%d.%m.%Y", time.localtime(ts))


def parse_address(text, default_port=DEFAULT_PORT):
    text = text.strip()
    port = default_port
    if text.count(":") == 1:
        text, p = text.rsplit(":", 1)
        port = int(p)
        if not 0 < port < 65536:
            raise ValueError(tr("port səhvdir", "invalid port"))
    if not text:
        raise ValueError(tr("ünvan boşdur", "address is empty"))
    return text, port


def log_error(text):
    """Writes errors to %APPDATA%\\SamirRemote\\error.log (there's no console in the .exe)."""
    try:
        os.makedirs(APP_DIR, exist_ok=True)
        with open(os.path.join(APP_DIR, "error.log"), "a", encoding="utf-8") as f:
            f.write(time.strftime("%Y-%m-%d %H:%M:%S ") + text.rstrip() + "\n")
    except OSError:
        pass


def hostname():
    try:
        return socket.gethostname()
    except Exception:
        return "PC"


def local_ips():
    ips = []
    try:
        for ip in socket.gethostbyname_ex(socket.gethostname())[2]:
            if not ip.startswith("127.") and ip not in ips:
                ips.append(ip)
    except Exception:
        pass
    # Tailscale (100.64.0.0/10) address first
    ips.sort(key=lambda ip: 0 if ip.startswith("100.") else 1)
    return ips


# ------------------------------------------------------------ language (az / en)
_LANG = ["az"]

def set_lang(lang):
    _LANG[0] = "en" if lang == "en" else "az"

def get_lang():
    return _LANG[0]

def tr(az, en):
    """Returns the text for the current language (Azerbaijani / English)."""
    return en if _LANG[0] == "en" else az


# ------------------------------------------------------------ 5.5: on disconnect, whose side is the problem on?
_PROBE_HOSTS = (("1.1.1.1", 443), ("8.8.8.8", 443), ("1.1.1.1", 53), ("9.9.9.9", 53))   # 443 — in case a company network blocks 53


_PHONE_NAME = re.compile(
    r"(phone|telefon|galaxy|iphone|ipad|redmi|xiaomi|poco|vivo|oppo|realme|huawei|honor|pixel|oneplus|"
    r"samsung|nokia|motorola|moto |infinix|tecno|\bitel\b|\bzte\b|nothing phone|sm-[a-z]\d|\bv2\d{3}|"
    r"\b[asmz]\d{2}\b|\bnote ?\d+|\bultra\b|\bpro max\b|\bfold|\bflip)", re.I)


def looks_like_phone(name):
    """6.3: does a device name look like a phone? ("Vuqar-nin S24 Ultra", "samsung SM-S928B") — same rule as the APK."""
    n = (name or "").lower()
    if not n or n.startswith(("desktop-", "laptop-")) or "kompüter" in n or "computer" in n:
        return False
    return bool(_PHONE_NAME.search(n))


def internet_ok(timeout=1.5):
    """Does this device have internet? Short TCP connect attempts to a few public DNS servers."""
    import socket as _s
    for host, port in _PROBE_HOSTS:
        try:
            c = _s.create_connection((host, port), timeout=timeout)
            c.close()
            return True
        except OSError:
            continue
    return False
