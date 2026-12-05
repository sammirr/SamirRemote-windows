"""Settings and the saved computer/phone list (%APPDATA%\\SamirRemote)."""
import json
import os
import threading
import time
import uuid

from . import winutil
from .common import APP_DIR, DEFAULT_PORT, MODE_PASSWORD, MODES, derive_key, hostname

SETTINGS_FILE = os.path.join(APP_DIR, "settings.json")
DEVICES_FILE = os.path.join(APP_DIR, "devices.json")
OLD_DEVICES_FILE = os.path.join(APP_DIR, "computers.json")   # from version 1


def _read_json(path, default):
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except Exception:
        return default


def _write_json(path, data):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False, indent=2)
    os.replace(tmp, path)


def _protect(b: bytes) -> str:
    if winutil.can_protect():
        return "dpapi:" + winutil.protect(b)
    return "hex:" + b.hex()           # only for a non-Windows test environment


def _unprotect(s):
    if not s:
        return None
    if s.startswith("dpapi:"):
        return winutil.unprotect(s[6:])
    if s.startswith("hex:"):
        try:
            return bytes.fromhex(s[4:])
        except ValueError:
            return None
    return None


def protect_text(text):
    return _protect(text.encode("utf-8")) if text else None


def unprotect_text(s):
    b = _unprotect(s)
    return b.decode("utf-8") if b else None


class Settings:
    DEFAULTS = {
        "name": "",
        "mode": MODE_PASSWORD,
        "salt": None,
        "key": None,
        "host_enabled": True,
        "port": DEFAULT_PORT,
        "clipboard": True,
        "tray_on_close": True,
        "inbox": "",
        "scrcpy_dir": "",
        "tray_hint_shown": False,
        "use_tls": True,          # viewer: try TLS when connecting (falls back to plain text if it fails)
        "tls_required": False,    # host: accept encrypted (TLS) connections only
        "lang": "az",             # interface language: "az" or "en"
        "fx_sounds": True,        # 5.2: opening / connected / disconnected sounds
        "fx_anim": True,          # 5.2: beam animations
        "fx_volume": 70,          # 5.2: volume 0–100
        "phone_mute": True,       # 6.0: mute the phone itself when its sound comes to the computer
        "setup_skip": [],         # 6.5: components the user declined in the first-run check (not asked again)
    }

    def __init__(self, path=SETTINGS_FILE):
        self.path = path
        self.lock = threading.Lock()
        self.data = dict(self.DEFAULTS)
        self.data.update(_read_json(path, {}))
        if self.data.get("mode") not in MODES:
            self.data["mode"] = MODE_PASSWORD
        self._cache = None

    def __getitem__(self, k):
        return self.data.get(k, self.DEFAULTS.get(k))

    def set(self, **kw):
        with self.lock:
            self.data.update(kw)
            self._cache = None
            _write_json(self.path, self.data)

    @property
    def display_name(self):
        return self["name"] or hostname()

    @property
    def default_inbox(self):
        return os.path.join(winutil.known_folder("desktop"), "SamirRemote faylları")

    @property
    def inbox(self):
        return self["inbox"] or self.default_inbox

    @property
    def has_password(self):
        return bool(self["salt"] and self["key"])

    def set_password(self, password):
        salt = os.urandom(16)
        key = derive_key(password, salt)
        self.set(salt=salt.hex(), key=_protect(key))

    def host_settings(self):
        """For HostServer (called on every connection, so it's cached)."""
        with self.lock:
            if self._cache is None:
                salt = bytes.fromhex(self["salt"]) if self["salt"] else None
                key = _unprotect(self["key"]) if self["key"] else None
                self._cache = {"mode": self["mode"], "salt": salt if key else None, "key": key,
                               "name": self.display_name, "inbox": self.inbox,
                               "tls_required": bool(self["tls_required"])}
            return dict(self._cache)


class DeviceStore:
    def __init__(self, path=DEVICES_FILE):
        self.path = path
        self.lock = threading.RLock()
        items = _read_json(path, None)
        if items is None:
            items = self._migrate_old()
        self.items = [self._normalize(it) for it in items if isinstance(it, dict) and it.get("host")]

    @staticmethod
    def _normalize(it):
        it.setdefault("id", uuid.uuid4().hex)
        it.setdefault("type", "pc")
        it.setdefault("name", it["host"])
        it.setdefault("port", DEFAULT_PORT if it["type"] == "pc" else 5555)
        it.setdefault("last", 0)
        it.setdefault("pw", None)
        it.setdefault("audio", False)
        # password format of the old version (plain base64 DPAPI)
        if it["pw"] and not str(it["pw"]).startswith(("dpapi:", "hex:")):
            it["pw"] = "dpapi:" + it["pw"]
        return it

    def _migrate_old(self):
        old = _read_json(OLD_DEVICES_FILE, [])
        return old if isinstance(old, list) else []

    def save(self):
        with self.lock:
            _write_json(self.path, self.items)

    def get(self, item_id):
        with self.lock:
            return next((i for i in self.items if i["id"] == item_id), None)

    def find(self, kind, host, port):
        with self.lock:
            return next((i for i in self.items
                         if i["type"] == kind and i["host"] == host and i["port"] == port), None)

    def snapshot(self):
        with self.lock:
            return [dict(i) for i in self.items]

    def add(self, kind, host, port, name=None, **extra):
        with self.lock:
            it = self.find(kind, host, port)
            if it is None:
                it = self._normalize({"type": kind, "host": host, "port": port,
                                      "name": name or host, **extra})
                self.items.insert(0, it)
            else:
                if name:
                    it["name"] = name
                it.update(extra)
            self.save()
            return it

    def touch(self, item_id, password=None, remember=None):
        """After a successful connection: update the time, move to the top of the list, save/delete the password."""
        with self.lock:
            it = self.get(item_id)
            if not it:
                return None
            it["last"] = time.time()
            if remember is True and password:
                it["pw"] = protect_text(password)
            elif remember is False:
                it["pw"] = None
            self.items.remove(it)
            self.items.insert(0, it)
            self.save()
            return it

    def update(self, item_id, **kw):
        with self.lock:
            it = self.get(item_id)
            if it:
                it.update(kw)
                self.save()
            return it

    def remove(self, item_id):
        with self.lock:
            self.items = [i for i in self.items if i["id"] != item_id]
            self.save()
