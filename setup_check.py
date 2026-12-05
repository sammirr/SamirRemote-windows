"""6.5: first-run component check for SamirBeam.exe (also works when run from Python).

The .exe already carries Python and every library inside it. What it cannot carry are
things that live in Windows itself — those are checked here and fixed with the user's consent:

  1. Windows Firewall rule  — so other devices can connect to this computer (one UAC prompt).
  2. Tailscale              — the network SamirBeam connects over (downloads the official installer).
  3. Desktop / Start-menu shortcut (exe only).
  4. H.264 decoder          — bundled in the exe; for the Python version it is reported if missing.

Every check is quiet when the component is already there. A component the user declined is not
asked about again (until they run "Check components" from the menu).
"""
import os
import subprocess
import sys
import tempfile
import threading
import urllib.request

from .common import log_error, tr

IS_WIN = os.name == "nt"
_NO_WINDOW = 0x08000000
RULE_NAME = "SamirBeam"
TAILSCALE_URL = "https://pkgs.tailscale.com/stable/tailscale-setup-latest.exe"


def frozen():
    return bool(getattr(sys, "frozen", False))


def program_path():
    """The program the firewall rule must allow: the exe, or pythonw.exe/python.exe for the script."""
    if frozen():
        return sys.executable
    exe = sys.executable
    pyw = os.path.join(os.path.dirname(exe), "pythonw.exe")
    return pyw if os.path.exists(pyw) else exe


def _run(args, timeout=15):
    return subprocess.run(args, capture_output=True, timeout=timeout, creationflags=_NO_WINDOW if IS_WIN else 0)


# ------------------------------------------------------------ 1) firewall
def firewall_ok():
    """True if an inbound allow rule for THIS program exists (or the firewall can't be queried)."""
    if not IS_WIN:
        return True
    try:
        r = _run(["netsh", "advfirewall", "firewall", "show", "rule", f"name={RULE_NAME}", "verbose"])
    except Exception as ex:
        log_error(f"firewall query failed: {ex!r}")
        return True                                   # can't tell — don't nag
    out = r.stdout.decode("utf-8", "replace") + r.stdout.decode("cp1252", "replace")
    if r.returncode != 0:
        return False
    return os.path.normcase(program_path()) in os.path.normcase(out)


def fix_firewall():
    """Adds the rule with one UAC prompt. True on success."""
    from . import winutil
    prog = program_path()
    cmd = (f'/c netsh advfirewall firewall delete rule name="{RULE_NAME}" program="{prog}" >nul 2>&1 & '
           f'netsh advfirewall firewall add rule name="{RULE_NAME}" dir=in action=allow '
           f'program="{prog}" enable=yes profile=any')
    code = winutil._run_elevated("cmd.exe", cmd)
    return code == 0 and firewall_ok()


# ------------------------------------------------------------ 2) Tailscale
def tailscale_path():
    if not IS_WIN:
        return "tailscale"
    for base in (os.environ.get("ProgramFiles"), os.environ.get("ProgramFiles(x86)")):
        if base:
            p = os.path.join(base, "Tailscale", "tailscale.exe")
            if os.path.exists(p):
                return p
    return None


def install_tailscale(progress=None):
    """Downloads the official installer and starts it (it shows its own window and UAC).
    Returns (True, None) when the installer was started, else (False, reason)."""
    dst = os.path.join(tempfile.gettempdir(), "tailscale-setup.exe")
    try:
        with urllib.request.urlopen(TAILSCALE_URL, timeout=30) as r, open(dst, "wb") as f:
            total = int(r.headers.get("Content-Length") or 0)
            got = 0
            while True:
                chunk = r.read(256 * 1024)
                if not chunk:
                    break
                f.write(chunk)
                got += len(chunk)
                if progress:
                    progress(got, total)
        if os.path.getsize(dst) < 1_000_000:          # an error page, not an installer
            return False, tr("yüklənən fayl natamamdır", "the download is incomplete")
        os.startfile(dst)                              # the installer asks for UAC itself
        return True, None
    except Exception as ex:
        log_error(f"Tailscale download failed: {ex!r}")
        return False, str(ex)


# ------------------------------------------------------------ 3) shortcut (exe only)
def _shortcut_paths():
    try:
        from . import winutil
        desk = winutil.known_folder("desktop")
    except Exception:
        desk = os.path.join(os.path.expanduser("~"), "Desktop")
    progs = os.path.join(os.environ.get("APPDATA", ""), "Microsoft", "Windows", "Start Menu", "Programs")
    return [os.path.join(desk, "SamirBeam.lnk"), os.path.join(progs, "SamirBeam.lnk")]


def installed_by_setup():
    """6.6: installed with SamirBeam-Setup (Inno Setup leaves unins000.exe next to the exe)."""
    return frozen() and os.path.exists(os.path.join(os.path.dirname(sys.executable), "unins000.exe"))


def shortcut_ok():
    if not (IS_WIN and frozen()) or installed_by_setup():
        return True                                   # the installer manages shortcuts (the user chose)
    if os.path.exists(_shortcut_paths()[0]):
        return True
    public = os.path.join(os.environ.get("PUBLIC", r"C:\Users\Public"), "Desktop", "SamirBeam.lnk")
    return os.path.exists(public)


def fix_shortcut():
    exe = sys.executable.replace("'", "''")
    lines = ["$ws = New-Object -ComObject WScript.Shell"]
    for p in _shortcut_paths():
        p = p.replace("'", "''")
        lines.append(f"$s = $ws.CreateShortcut('{p}'); $s.TargetPath = '{exe}'; "
                     f"$s.WorkingDirectory = '{os.path.dirname(exe)}'; $s.IconLocation = '{exe},0'; $s.Save()")
    try:
        r = _run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", "; ".join(lines)], 30)
        return r.returncode == 0 and shortcut_ok()
    except Exception as ex:
        log_error(f"shortcut failed: {ex!r}")
        return False


# ------------------------------------------------------------ 4) H.264 decoder
def decoder_ok():
    try:
        from .h264_decode import h264_available
        return bool(h264_available())
    except Exception:
        return False


# ------------------------------------------------------------ the check
def missing(skipped=()):
    """List of missing component keys (in the order they're offered), minus the ones the user declined."""
    out = []
    if not firewall_ok():
        out.append("firewall")
    if tailscale_path() is None:
        out.append("tailscale")
    if not shortcut_ok():
        out.append("shortcut")
    if not frozen() and not decoder_ok():
        out.append("decoder")
    return [k for k in out if k not in skipped]


def run_check(app, manual=False):
    """Runs the checks in the background and asks about each missing component on the UI thread."""
    def work():
        try:
            skipped = () if manual else tuple(app.settings["setup_skip"] or ())
            todo = missing(skipped)
        except Exception as ex:
            log_error(f"setup check failed: {ex!r}")
            return
        if not todo:
            if manual:
                app.call(app._setup_report, tr("✔ Bütün komponentlər yerindədir.", "✔ All components are in place."))
            return
        app.call(app._setup_offer, todo)
    threading.Thread(target=work, daemon=True, name="setup-check").start()
