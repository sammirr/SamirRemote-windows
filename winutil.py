"""Windows-specific helpers. On other systems (during tests) they use simple stand-ins."""
import base64
import ctypes
import os
import string
import sys
import uuid

IS_WIN = sys.platform == "win32"


def set_dpi_aware():
    if not IS_WIN:
        return
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(2)
    except Exception:
        try:
            ctypes.windll.user32.SetProcessDPIAware()
        except Exception:
            pass


# ------------------------------------------------------------ DPAPI
if IS_WIN:
    from ctypes import wintypes

    class _Blob(ctypes.Structure):
        _fields_ = [("cbData", wintypes.DWORD), ("pbData", ctypes.POINTER(ctypes.c_char))]

    def _dpapi(data, protect):
        buf = ctypes.create_string_buffer(data, len(data))
        inb = _Blob(len(data), ctypes.cast(buf, ctypes.POINTER(ctypes.c_char)))
        out = _Blob()
        fn = ctypes.windll.crypt32.CryptProtectData if protect else ctypes.windll.crypt32.CryptUnprotectData
        if not fn(ctypes.byref(inb), None, None, None, None, 0, ctypes.byref(out)):
            raise OSError("DPAPI error")
        try:
            return ctypes.string_at(out.pbData, out.cbData)
        finally:
            ctypes.windll.kernel32.LocalFree(out.pbData)


def can_protect():
    return IS_WIN


def protect(data: bytes) -> str:
    """Encrypts so that only this Windows user can decrypt it."""
    if not IS_WIN:
        raise OSError("Windows only")
    return base64.b64encode(_dpapi(data, True)).decode()


def unprotect(text: str):
    if not IS_WIN or not text:
        return None
    try:
        return _dpapi(base64.b64decode(text), False)
    except Exception:
        return None


# ------------------------------------------------------------ qovluqlar
_FOLDER_IDS = {
    "desktop": "{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}",
    "downloads": "{374DE290-123F-4565-9164-39C4925E467B}",
    "documents": "{FDD39AD0-238F-46AF-ADB4-6C85480369C7}",
    "pictures": "{33E28130-4E1E-4676-835A-98395C3BC3BB}",
}
_FALLBACK = {"desktop": "Desktop", "downloads": "Downloads",
             "documents": "Documents", "pictures": "Pictures"}


def known_folder(name):
    if IS_WIN:
        try:
            class GUID(ctypes.Structure):
                _fields_ = [("Data1", ctypes.c_ulong), ("Data2", ctypes.c_ushort),
                            ("Data3", ctypes.c_ushort), ("Data4", ctypes.c_ubyte * 8)]
            u = uuid.UUID(_FOLDER_IDS[name])
            g = GUID(u.fields[0], u.fields[1], u.fields[2],
                     (ctypes.c_ubyte * 8).from_buffer_copy(u.bytes[8:]))
            p = ctypes.c_wchar_p()
            if ctypes.windll.shell32.SHGetKnownFolderPath(ctypes.byref(g), 0, None, ctypes.byref(p)) == 0:
                path = p.value
                ctypes.windll.ole32.CoTaskMemFree(p)
                if path:
                    return path
        except Exception:
            pass
    return os.path.join(os.path.expanduser("~"), _FALLBACK[name])


def quick_folders():
    from .common import tr
    return [(tr("Masaüstü", "Desktop"), known_folder("desktop")),
            (tr("Yükləmələr", "Downloads"), known_folder("downloads")),
            (tr("Sənədlər", "Documents"), known_folder("documents")),
            (tr("Şəkillər", "Pictures"), known_folder("pictures"))]


def drives():
    if IS_WIN:
        return [f"{c}:\\" for c in string.ascii_uppercase if os.path.exists(f"{c}:\\")]
    return ["/"]


def open_folder(path):
    try:
        if IS_WIN:
            os.startfile(path)
    except Exception:
        pass


# ------------------------------------------------------------ start with Windows
RUN_KEY = r"Software\Microsoft\Windows\CurrentVersion\Run"
RUN_NAME = "SamirRemote"


def autostart_command():
    if getattr(sys, "frozen", False):            # .exe
        return f'"{sys.executable}" --tray'
    exe = sys.executable
    pyw = os.path.join(os.path.dirname(exe), "pythonw.exe")
    if os.path.exists(pyw):
        exe = pyw
    script = os.path.abspath(sys.argv[0])
    return f'"{exe}" "{script}" --tray'


def get_autostart():
    if not IS_WIN:
        return False
    import winreg
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, RUN_KEY) as k:
            winreg.QueryValueEx(k, RUN_NAME)
            return True
    except OSError:
        return False


def set_autostart(enabled):
    if not IS_WIN:
        return
    import winreg
    with winreg.OpenKey(winreg.HKEY_CURRENT_USER, RUN_KEY, 0, winreg.KEY_SET_VALUE) as k:
        if enabled:
            winreg.SetValueEx(k, RUN_NAME, 0, winreg.REG_SZ, autostart_command())
        else:
            try:
                winreg.DeleteValue(k, RUN_NAME)
            except OSError:
                pass


def refresh_autostart_path():
    """If the program was moved, updates the path in the registry."""
    if get_autostart():
        try:
            set_autostart(True)
        except OSError:
            pass


# ====================================================================== 5.1: Administrator mode
# Windows blocks a normal (non-admin) program from sending clicks/keys to admin windows
# (Task Manager, regedit, installers) (UIPI). SamirBeam must run as admin to control them.
# We do it with a "scheduled task" (highest privileges, automatic at logon): UAC asks once,
# then the program opens as admin every time without asking. (The UAC "Yes/No" dialog is on a secure desktop —
# no remote control program can control it without being admin.)
import subprocess as _sp

TASK_NAME = "SamirBeam"
_NO_WINDOW = 0x08000000


def is_admin():
    if not IS_WIN:
        return False
    try:
        return bool(ctypes.windll.shell32.IsUserAnAdmin())
    except Exception:
        return False


def admin_mode_enabled():
    """Is the SamirBeam task (admin mode) installed?"""
    if not IS_WIN:
        return False
    try:
        r = _sp.run(["schtasks", "/Query", "/TN", TASK_NAME], capture_output=True, timeout=10,
                    creationflags=_NO_WINDOW)
        return r.returncode == 0
    except Exception:
        return False


def _run_elevated(exe, params, timeout_ms=60000):
    """Runs the exe via UAC (admin) and waits for it to finish. Exit code; None if UAC was declined."""
    if not IS_WIN:
        return None

    class SHELLEXECUTEINFOW(ctypes.Structure):
        _fields_ = [("cbSize", wintypes.DWORD), ("fMask", ctypes.c_ulong), ("hwnd", wintypes.HWND),
                    ("lpVerb", wintypes.LPCWSTR), ("lpFile", wintypes.LPCWSTR),
                    ("lpParameters", wintypes.LPCWSTR), ("lpDirectory", wintypes.LPCWSTR),
                    ("nShow", ctypes.c_int), ("hInstApp", wintypes.HINSTANCE), ("lpIDList", ctypes.c_void_p),
                    ("lpClass", wintypes.LPCWSTR), ("hkeyClass", wintypes.HKEY), ("dwHotKey", wintypes.DWORD),
                    ("hIconOrMonitor", wintypes.HANDLE), ("hProcess", wintypes.HANDLE)]

    sei = SHELLEXECUTEINFOW()
    sei.cbSize = ctypes.sizeof(sei)
    sei.fMask = 0x00000040                      # SEE_MASK_NOCLOSEPROCESS
    sei.lpVerb = "runas"
    sei.lpFile = exe
    sei.lpParameters = params
    sei.nShow = 0                               # SW_HIDE
    if not ctypes.windll.shell32.ShellExecuteExW(ctypes.byref(sei)):
        return None                             # the user pressed "No" in UAC
    if not sei.hProcess:
        return 0
    k32 = ctypes.windll.kernel32
    k32.WaitForSingleObject(sei.hProcess, timeout_ms)
    code = wintypes.DWORD(1)
    k32.GetExitCodeProcess(sei.hProcess, ctypes.byref(code))
    k32.CloseHandle(sei.hProcess)
    return code.value


def _task_command():
    """Command the task will run (pythonw + script, or .exe) — quotes escaped for /TR."""
    if getattr(sys, "frozen", False):
        return f'\\"{sys.executable}\\" --tray'
    exe = sys.executable
    pyw = os.path.join(os.path.dirname(exe), "pythonw.exe")
    if os.path.exists(pyw):
        exe = pyw
    script = os.path.abspath(sys.argv[0])
    return f'\\"{exe}\\" \\"{script}\\" --tray'


def set_admin_mode(enabled):
    """True: create the admin task (UAC asks once). False: delete it. Success → True."""
    if not IS_WIN:
        return False
    if enabled:
        user = os.environ.get("USERNAME", "")
        dom = os.environ.get("USERDOMAIN", "")
        ru = f'{dom}\\{user}' if dom else user
        params = (f'/Create /F /TN "{TASK_NAME}" /SC ONLOGON /RL HIGHEST /IT '
                  f'/RU "{ru}" /TR "{_task_command()}"')
    else:
        params = f'/Delete /F /TN "{TASK_NAME}"'
    code = _run_elevated("schtasks.exe", params)
    if code != 0:
        return False
    if enabled:
        try:
            set_autostart(False)               # the old (normal) autostart must not beat the admin instance
        except OSError:
            pass
    return True


def restart_as_admin():
    """Runs the task 2 s later (after this instance closes) — opens as admin without a UAC prompt."""
    if not IS_WIN:
        return False
    try:
        _sp.Popen(["cmd", "/c", f'timeout /t 2 /nobreak >nul & schtasks /Run /TN "{TASK_NAME}"'],
                  creationflags=_NO_WINDOW | 0x00000008)          # DETACHED_PROCESS
        return True
    except Exception:
        return False


_fg_cache = [0.0, False]


def foreground_is_admin_window():
    """Does the foreground window belong to an admin (elevated) process? If we aren't admin we can't control it."""
    if not IS_WIN:
        return False
    import time as _t
    now = _t.time()
    if now - _fg_cache[0] < 0.8:
        return _fg_cache[1]
    _fg_cache[0] = now
    res = False
    try:
        u32, k32, adv = ctypes.windll.user32, ctypes.windll.kernel32, ctypes.windll.advapi32
        u32.GetForegroundWindow.restype = wintypes.HWND
        k32.OpenProcess.restype = wintypes.HANDLE
        k32.OpenProcess.argtypes = [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD]
        hwnd = u32.GetForegroundWindow()
        if hwnd:
            pid = wintypes.DWORD(0)
            u32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
            if pid.value and pid.value != os.getpid():
                hp = k32.OpenProcess(0x1000, False, pid.value)        # PROCESS_QUERY_LIMITED_INFORMATION
                if hp:
                    tok = wintypes.HANDLE()
                    if adv.OpenProcessToken(hp, 0x0008, ctypes.byref(tok)):   # TOKEN_QUERY
                        elev = wintypes.DWORD(0)
                        ret = wintypes.DWORD(0)
                        if adv.GetTokenInformation(tok, 20, ctypes.byref(elev), 4, ctypes.byref(ret)):  # TokenElevation
                            res = bool(elev.value)
                        k32.CloseHandle(tok)
                    else:
                        res = True              # a normal process can't read an admin process's "token" → admin
                    k32.CloseHandle(hp)
    except Exception:
        res = False
    _fg_cache[1] = res
    return res
