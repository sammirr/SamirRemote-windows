"""Android phone control: adb + scrcpy (github.com/Genymobile/scrcpy)."""
import glob
import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import urllib.request
import zipfile

from .common import APP_DIR

SCRCPY_HOME = os.path.join(APP_DIR, "scrcpy")
RELEASE_API = "https://api.github.com/repos/Genymobile/scrcpy/releases/latest"
NO_WINDOW = 0x08000000 if sys.platform == "win32" else 0
EXE = ".exe" if sys.platform == "win32" else ""


def _search_dirs(custom_dir):
    dirs = []
    if custom_dir:
        dirs.append(custom_dir)
    base = os.path.dirname(sys.executable if getattr(sys, "frozen", False) else os.path.abspath(sys.argv[0]))
    dirs += [os.path.join(base, "scrcpy"), base]
    dirs += sorted(glob.glob(os.path.join(SCRCPY_HOME, "*")), reverse=True) + [SCRCPY_HOME]
    return dirs


def find_tools(custom_dir=""):
    """(scrcpy_path, adb_path) or (None, None)."""
    for d in _search_dirs(custom_dir):
        s = os.path.join(d, "scrcpy" + EXE)
        a = os.path.join(d, "adb" + EXE)
        if os.path.isfile(s) and os.path.isfile(a):
            return s, a
    s, a = shutil.which("scrcpy"), shutil.which("adb")
    if s and a:
        return s, a
    return None, None


def download_scrcpy(progress=None):
    """Downloads the latest version from GitHub and extracts it into %APPDATA%\\SamirRemote\\scrcpy."""
    req = urllib.request.Request(RELEASE_API, headers={"User-Agent": "SamirRemote",
                                                       "Accept": "application/vnd.github+json"})
    with urllib.request.urlopen(req, timeout=20) as r:
        rel = json.load(r)
    asset = next((a for a in rel.get("assets", [])
                  if "win64" in a["name"] and a["name"].endswith(".zip")), None)
    if not asset:
        raise RuntimeError("scrcpy Windows build not found")
    os.makedirs(SCRCPY_HOME, exist_ok=True)
    tmp = os.path.join(tempfile.gettempdir(), asset["name"])
    with urllib.request.urlopen(asset["browser_download_url"], timeout=60) as r, open(tmp, "wb") as f:
        total = int(r.headers.get("Content-Length") or asset.get("size") or 0)
        got = 0
        while True:
            chunk = r.read(256 * 1024)
            if not chunk:
                break
            f.write(chunk)
            got += len(chunk)
            if progress:
                progress(got, total)
    with zipfile.ZipFile(tmp) as z:
        root = os.path.abspath(SCRCPY_HOME)
        for m in z.infolist():
            target = os.path.abspath(os.path.join(root, m.filename))
            if os.path.commonpath([root, target]) != root:
                raise RuntimeError("the zip file looks suspicious")
        z.extractall(root)
    try:
        os.remove(tmp)
    except OSError:
        pass
    return find_tools()


def _run(args, timeout=20):
    p = subprocess.run(args, capture_output=True, text=True, timeout=timeout,
                       creationflags=NO_WINDOW, encoding="utf-8", errors="replace")
    return p.returncode, (p.stdout + p.stderr).strip()


def adb_pair(adb, host, pair_port, code):
    rc, out = _run([adb, "pair", f"{host}:{pair_port}", str(code)], timeout=30)
    ok = rc == 0 and "success" in out.lower()
    return ok, out


def adb_connect(adb, host, port):
    serial = f"{host}:{port}"
    rc, out = _run([adb, "connect", serial], timeout=25)
    low = out.lower()
    ok = rc == 0 and ("connected to" in low) and "failed" not in low and "unable" not in low
    return ok, out, serial


def adb_disconnect(adb, serial):
    try:
        _run([adb, "disconnect", serial], timeout=10)
    except Exception:
        pass


def launch_scrcpy(scrcpy, adb, serial, title, audio=False, max_size=1600, bitrate="6M"):
    args = [scrcpy, "-s", serial, "--window-title", title, "--video-bit-rate", bitrate,
            "--max-size", str(max_size), "--max-fps", "30"]
    if not audio:
        args.append("--no-audio")
    env = dict(os.environ)
    env["ADB"] = adb                       # make scrcpy use the same adb
    return subprocess.Popen(args, cwd=os.path.dirname(scrcpy), env=env, creationflags=NO_WINDOW,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                            encoding="utf-8", errors="replace")


def port_open(host, port, timeout=2.0):
    try:
        with socket.create_connection((host, port), timeout=timeout):
            return True
    except OSError:
        return False
