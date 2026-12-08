"""8.x: "Set up the phone automatically (USB)".

The phone is connected by a USB cable with "USB debugging" turned on. Through Google's own ADB tool
(downloaded once into %APPDATA%\\SamirRemote\\platform-tools) SamirBeam gives the phone app every permission
it needs in a few seconds — including the ones Android never lets an app turn on by itself
(Accessibility = control, "Allow restricted settings").

Nothing is installed on the phone and nothing outside SamirBeam's own permissions is changed.
"""
import io
import os
import re
import subprocess
import sys
import threading
import time
import urllib.request
import zipfile

from .common import APP_DIR, tr

PKG = "az.samir.remote"
SERVICE = PKG + "/" + PKG + ".RemoteInputService"
ADB_URL = "https://dl.google.com/android/repository/platform-tools-latest-windows.zip"
IS_WIN = sys.platform.startswith("win")
_NO_WINDOW = 0x08000000


# ------------------------------------------------------------ adb itself
def _adb_candidates():
    exe = "adb.exe" if IS_WIN else "adb"
    here = os.path.dirname(os.path.abspath(sys.executable if getattr(sys, "frozen", False)
                                           else (sys.argv[0] if sys.argv and sys.argv[0] else ".")))
    yield os.path.join(APP_DIR, "platform-tools", exe)
    yield os.path.join(here, "platform-tools", exe)
    local = os.environ.get("LOCALAPPDATA", "")
    if local:
        yield os.path.join(local, "Android", "Sdk", "platform-tools", exe)
    for d in os.environ.get("PATH", "").split(os.pathsep):
        if d:
            yield os.path.join(d.strip('"'), exe)


def find_adb():
    for p in _adb_candidates():
        if os.path.isfile(p):
            return p
    return None


def download_adb(log):
    """Google's official platform-tools (≈7 MB) → %APPDATA%\\SamirRemote\\platform-tools."""
    log(tr("ADB yüklənir (Google-un rəsmi aləti, ~7 MB)…", "Downloading ADB (Google's official tool, ~7 MB)…"))
    req = urllib.request.Request(ADB_URL, headers={"User-Agent": "SamirBeam"})
    with urllib.request.urlopen(req, timeout=60) as r:
        data = r.read()
    os.makedirs(APP_DIR, exist_ok=True)
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        z.extractall(APP_DIR)                 # the zip's top folder is "platform-tools"
    p = find_adb()
    if not p:
        raise RuntimeError("adb.exe not found after download")
    return p


def run(adb, *args, timeout=20):
    """→ (exit code, text). Never raises for a command that merely fails."""
    try:
        r = subprocess.run([adb] + list(args), capture_output=True, timeout=timeout,
                           creationflags=_NO_WINDOW if IS_WIN else 0)
        out = (r.stdout or b"").decode("utf-8", "replace") + (r.stderr or b"").decode("utf-8", "replace")
        return r.returncode, out.strip()
    except subprocess.TimeoutExpired:
        return -1, "timeout"
    except Exception as e:                    # noqa: BLE001 — report, don't crash the dialog
        return -1, str(e)


def devices(adb):
    """[(serial, state)] — state: device / unauthorized / offline."""
    code, out = run(adb, "devices", timeout=15)
    res = []
    for line in out.splitlines()[1:]:
        parts = line.split()
        if len(parts) >= 2:
            res.append((parts[0], parts[1]))
    return res


def shell(adb, serial, cmd, timeout=20):
    return run(adb, "-s", serial, "shell", cmd, timeout=timeout)


# ------------------------------------------------------------ the setup
def _ok(code, out):
    low = out.lower()
    return code == 0 and not any(w in low for w in ("exception", "error", "unknown", "not found", "denied", "failure"))


def setup_phone(adb, serial, log):
    """Gives SamirBeam every permission it needs. Returns [(name, ok)]."""
    results = []

    def step(name, *cmds, check=None):
        good = False
        for c in cmds:                        # first command that works is enough
            code, out = shell(adb, serial, c)
            if _ok(code, out):
                good = True
                break
        if check is not None:
            try:
                good = check()
            except Exception:                 # noqa: BLE001
                pass
        results.append((name, good))
        log(("✓ " if good else "• ") + name)

    sdk = 0
    code, out = shell(adb, serial, "getprop ro.build.version.sdk")
    if code == 0 and out.strip().isdigit():
        sdk = int(out.strip())
    brand = shell(adb, serial, "getprop ro.product.brand")[1].strip().lower()

    # 1. "Allow restricted settings" (Android 13+) — must come before Accessibility
    if sdk >= 33:
        step(tr("Məhdud ayarlara icazə", "Allow restricted settings"),
             "appops set %s ACCESS_RESTRICTED_SETTINGS allow" % PKG)

    # 2. Accessibility (control) — keep the services that are already on
    cur = shell(adb, serial, "settings get secure enabled_accessibility_services")[1].strip()
    items = [s for s in cur.split(":") if s and s != "null" and s.lower() != SERVICE.lower()]
    items.append(SERVICE)
    value = ":".join(items)

    def acc_on():
        now = shell(adb, serial, "settings get secure enabled_accessibility_services")[1]
        return SERVICE.lower() in now.lower()
    step(tr("İdarə icazəsi (Əlçatanlıq)", "Control permission (Accessibility)"),
         "settings put secure enabled_accessibility_services '%s'" % value, check=acc_on)
    shell(adb, serial, "settings put secure accessibility_enabled 1")

    # 3. notifications / microphone
    if sdk >= 33:
        step(tr("Bildiriş icazəsi", "Notification permission"),
             "pm grant %s android.permission.POST_NOTIFICATIONS" % PKG)
    step(tr("Mikrofon (telefonun səsi)", "Microphone (phone sound)"),
         "pm grant %s android.permission.RECORD_AUDIO" % PKG)

    # 4. battery — never put to sleep / never restricted in the background
    step(tr("Batareya məhdudiyyəti söndürüldü", "Battery optimization turned off"),
         "dumpsys deviceidle whitelist +%s" % PKG)
    shell(adb, serial, "cmd appops set %s RUN_ANY_IN_BACKGROUND allow" % PKG)
    shell(adb, serial, "cmd appops set %s RUN_IN_BACKGROUND allow" % PKG)

    # 5. "Allow" window over other apps
    step(tr("Digər tətbiqlərin üstündə göstər", "Display over other apps"),
         "appops set %s SYSTEM_ALERT_WINDOW allow" % PKG)
    if "xiaomi" in brand or "redmi" in brand or "poco" in brand:
        # MIUI / HyperOS: "background pop-ups" (10021) and "show on lock screen" (10020)
        step(tr("Arxa fonda pəncərə (Xiaomi)", "Background pop-ups (Xiaomi)"),
             "appops set %s 10021 allow" % PKG)
        shell(adb, serial, "appops set %s 10020 allow" % PKG)
    if sdk >= 34:
        step(tr("Tam ekran sorğu", "Full-screen request"),
             "appops set %s USE_FULL_SCREEN_INTENT allow" % PKG)

    # 6. files
    if sdk >= 30:
        step(tr("Fayllara icazə", "File access"),
             "appops set %s MANAGE_EXTERNAL_STORAGE allow" % PKG)
    else:
        step(tr("Fayllara icazə", "File access"),
             "pm grant %s android.permission.WRITE_EXTERNAL_STORAGE" % PKG)
        shell(adb, serial, "pm grant %s android.permission.READ_EXTERNAL_STORAGE" % PKG)

    # 7. screen sharing: don't ask "Start recording?" every time (some phones still ask — harmless)
    step(tr("Ekran paylaşımı sualı", "Screen-sharing question"),
         "appops set %s PROJECT_MEDIA allow" % PKG)
    return results


def setup_flow(log, done):
    """Whole flow in a thread: adb → device → permissions. done(ok, message)."""
    def work():
        try:
            adb = find_adb() or download_adb(log)
            run(adb, "start-server", timeout=30)
            log(tr("Telefon axtarılır (USB)…", "Looking for the phone (USB)…"))
            deadline = time.time() + 90
            serial = None
            told = set()
            while time.time() < deadline:
                devs = devices(adb)
                ready = [s for s, st in devs if st == "device"]
                if ready:
                    serial = ready[0]
                    break
                states = {st for _, st in devs}
                if "unauthorized" in states and "unauth" not in told:
                    told.add("unauth")
                    log(tr("Telefonda “USB sazlamaya icazə verilsin?” pəncərəsi çıxıb → “İcazə ver” bas.",
                           "On the phone “Allow USB debugging?” appeared → tap “Allow”."))
                if not devs and "none" not in told:
                    told.add("none")
                    log(tr("Telefon görünmür. Kabeli qoş və telefonda “USB sazlama” açıq olsun "
                           "(Ayarlar → Telefon haqqında → “Versiya nömrəsi”nə 7 dəfə toxun → "
                           "Tərtibatçı seçimləri → USB sazlama).",
                           "No phone found. Plug in the cable and turn on “USB debugging” on the phone "
                           "(Settings → About phone → tap “Build number” 7 times → Developer options → USB debugging)."))
                time.sleep(2)
            if not serial:
                done(False, tr("Telefon tapılmadı (90 saniyə).", "No phone found (90 seconds)."))
                return
            code, out = shell(adb, serial, "pm list packages %s" % PKG)
            if ("package:" + PKG) not in out:
                done(False, tr("Bu telefonda SamirBeam qurulmayıb — əvvəlcə APK-nı qur.",
                               "SamirBeam isn't installed on this phone — install the APK first."))
                return
            model = shell(adb, serial, "getprop ro.product.model")[1].strip()
            log(tr("Telefon: ", "Phone: ") + model)
            res = setup_phone(adb, serial, log)
            good = sum(1 for _, ok in res if ok)
            done(True, tr("Hazırdır: %d / %d icazə verildi." % (good, len(res)),
                          "Done: %d / %d permissions granted." % (good, len(res))))
        except Exception as e:                # noqa: BLE001
            done(False, tr("Alınmadı: ", "Failed: ") + str(e))

    threading.Thread(target=work, daemon=True, name="adb-setup").start()


# ------------------------------------------------------------ window
def open_dialog(app):
    import tkinter as tk
    from . import ui_theme as T

    w = T.dialog(app.root, tr("Telefonu avtomatik qur (USB)", "Set up the phone automatically (USB)"))
    T.label(w, tr("Telefonu kabel ilə qoş. Telefonda bir dəfə “USB sazlama” açıq olmalıdır.\n"
                  "SamirBeam lazım olan bütün icazələri özü verəcək — Əlçatanlıq da daxil.",
                  "Connect the phone with a cable. “USB debugging” must be on once on the phone.\n"
                  "SamirBeam will give itself every permission it needs — Accessibility included."),
            padx=20, pady=12, justify="left").pack(anchor="w")
    box = tk.Text(w, width=72, height=16, bg=T.CARD, fg=T.TEXT, relief="flat", font=(T.FONT, 10),
                  wrap="word", highlightthickness=0)
    box.pack(padx=20, fill="both", expand=True)
    box.configure(state="disabled")
    row = tk.Frame(w, bg=T.PANEL)
    row.pack(fill="x", padx=20, pady=14)

    def log(text):
        def put():
            try:
                box.configure(state="normal")
                box.insert("end", text + "\n")
                box.see("end")
                box.configure(state="disabled")
            except tk.TclError:
                pass
        try:
            app.root.after(0, put)
        except Exception:                     # noqa: BLE001
            pass

    def done(ok, msg):
        log("")
        log(("✓ " if ok else "✕ ") + msg)
        if ok:
            log(tr("Telefonda SamirBeam-ı aç — sihirbaz yaşıl olmalıdır.",
                   "Open SamirBeam on the phone — the wizard should be green."))
        try:
            app.root.after(0, lambda: start_btn.configure(state="normal"))
        except Exception:                     # noqa: BLE001
            pass

    def start():
        start_btn.configure(state="disabled")
        setup_flow(log, done)

    start_btn = T.button(row, tr("Başla", "Start"), start)
    start_btn.pack(side="right")
    T.button(row, tr("Bağla", "Close"), w.destroy, "dark").pack(side="right", padx=8)
    T.center(w, app.root)
