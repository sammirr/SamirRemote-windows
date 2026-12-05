"""Type of the Tailscale connection: direct, or via a relay (DERP) (slow)."""
import json
import os
import shutil
import subprocess
import sys

NO_WINDOW = 0x08000000 if sys.platform == "win32" else 0


def tailscale_exe():
    for p in (os.path.join(os.environ.get("ProgramFiles", r"C:\Program Files"), "Tailscale", "tailscale.exe"),
              os.path.join(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"), "Tailscale", "tailscale.exe")):
        if os.path.isfile(p):
            return p
    return shutil.which("tailscale")


def parse_peer(status, ip):
    """From the status --json output: ("direct", address) / ("relay", region) / None."""
    for peer in (status.get("Peer") or {}).values():
        if ip in (peer.get("TailscaleIPs") or []):
            if peer.get("CurAddr"):
                return "direct", peer["CurAddr"]
            return "relay", peer.get("Relay") or ""
    return None


def peer_connection(ip):
    exe = tailscale_exe()
    if not exe or not ip.startswith("100."):
        return None
    try:
        p = subprocess.run([exe, "status", "--json"], capture_output=True, timeout=6,
                           creationflags=NO_WINDOW)
        return parse_peer(json.loads(p.stdout.decode("utf-8", "replace")), ip)
    except Exception:
        return None
