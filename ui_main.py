"""Main window (AnyDesk style): "This computer" on the left, device cards on the right."""
import concurrent.futures
import os
import queue
import socket
import sys
import threading
import time
import traceback
import tkinter as tk
from tkinter import font as tkfont
from tkinter import messagebox

from . import setup_check, fx, adb_setup
from . import phone
from . import ui_theme as T
from . import winutil
from .client_core import REASONS, Cancelled, reason_info, reason_text, ClientSession, ConnectError, error_key, probe
from .common import (APP_NAME, APP_VERSION, CLIPBOARD_MAX, MODE_ASK, MODES, ago, local_ips, looks_like_phone, mode_text,
                     log_error, parse_address, set_lang, get_lang, tr)
from .config import DeviceStore, Settings, unprotect_text
from .host import HostCallbacks, HostServer
from .tray import Tray
from .ui_dialogs import (ActiveBanner, ApprovalDialog, PasswordDialog, PhoneDialog, SettingsDialog,
                         Toast, ask_address, ask_text, set_password_dialog)
from .ui_viewer import Bridge, Viewer

try:
    from tkinterdnd2 import TkinterDnD
except Exception:
    TkinterDnD = None

INSTANCE_PORT = 47391
PING_EVERY = 10
STATUS_LOOK = {
    "online": (T.GREEN, ("Onlayn", "Online")),
    "busy": (T.ORANGE, ("Məşğul", "Busy")),
    "offline": (T.GRAY, ("Oflayn", "Offline")),
    None: (T.GRAY, ("yoxlanır…", "checking…")),
}


# ====================================================================== single instance
def claim_instance():
    """If the program is already open, tells it to "show" and returns None."""
    s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
        s.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
    try:
        s.bind(("127.0.0.1", INSTANCE_PORT))
        s.listen(4)
        return s
    except OSError:
        s.close()
        try:
            with socket.create_connection(("127.0.0.1", INSTANCE_PORT), timeout=2) as c:
                c.sendall(b"show")
        except OSError:
            pass
        return None


# ====================================================================== server callbacks
class HostBridge(HostCallbacks):
    def __init__(self, app):
        self.app = app

    def session_started(self, name, ip):
        self.app.call(self.app.on_host_session, name)

    def session_ended(self, name):
        self.app.call(self.app.on_host_session, None)

    def ask_approval(self, name, ip):
        ev = threading.Event()
        res = {"ok": False}

        def done(ok):
            res["ok"] = ok
            ev.set()

        self.app.call(lambda: ApprovalDialog(self.app.root, name, ip, done))
        ev.wait(ApprovalDialog.TIMEOUT + 10)
        return res["ok"]

    def clipboard(self, text):
        self.app.call(self.app.on_remote_clipboard, text, "host")

    def files_received(self, folder, count, errors):
        self.app.call(self.app.on_files_received, folder, count, errors)


# ====================================================================== application
class App:
    def __init__(self, instance_sock, start_hidden=False):
        winutil.set_dpi_aware()
        self.settings = Settings()
        fx.init(self.settings)
        set_lang(self.settings["lang"])
        self.store = DeviceStore()
        self.root = root = TkinterDnD.Tk() if TkinterDnD else tk.Tk()
        self.q = queue.Queue()
        self.viewers = []
        self.status = {}
        self.reasons = {}
        self.battery = {}
        self.cards = {}
        self.host = None
        self.host_error = None
        self.host_session = None
        self.banner = None
        self.clip_last = None
        self.connecting = False
        self.quitting = False
        self.ping_wake = threading.Event()
        self.cols = 3
        self.ips = local_ips()

        root.title(APP_NAME)
        root.configure(bg=T.BG)
        root.geometry("1000x640")
        root.minsize(780, 480)
        T.setup_styles(root)
        self._set_window_icon()
        self._build()

        self.tray = Tray(on_open=lambda: self.call(self.show_window),
                         on_toggle_host=lambda: self.call(self.toggle_host),
                         is_host_on=lambda: bool(self.settings["host_enabled"]),
                         on_quit=lambda: self.call(self.quit))
        root.protocol("WM_DELETE_WINDOW", self.on_close)
        winutil.refresh_autostart_path()

        if not start_hidden:
            self._show_splash()
        self.start_host()
        self.refresh_cards()
        threading.Thread(target=self._pinger, daemon=True, name="pinger").start()
        threading.Thread(target=self._instance_listener, args=(instance_sock,), daemon=True).start()
        root.after(40, self._pump)
        root.after(700, self._clip_poll)
        root.after(30000, self._refresh_ips)
        if not start_hidden:
            root.after(4500, lambda: setup_check.run_check(self))     # 6.5: missing Windows components
        if start_hidden:
            if self.tray.ok:
                root.withdraw()
            else:
                root.iconify()

    # ------------------------------------------------------------------ cross-thread
    def call(self, fn, *args):
        """Safely call a UI function from any thread."""
        self.q.put((fn, args))

    def _pump(self):
        if self.quitting:
            return
        self.root.after(40, self._pump)       # schedule first: keep working even if a modal dialog opens
        for _ in range(300):
            try:
                fn, args = self.q.get_nowait()
            except queue.Empty:
                break
            try:
                fn(*args)
            except Exception:
                log_error("UI: " + traceback.format_exc())

    def ask_blocking(self, fn):
        """Opens a UI dialog from the network thread and waits for the result."""
        ev = threading.Event()
        box = {}

        def run():
            try:
                box["v"] = fn()
            finally:
                ev.set()

        self.call(run)
        ev.wait()
        return box.get("v")

    def _instance_listener(self, sock):
        if sock is None:
            return
        while True:
            try:
                c, _ = sock.accept()
            except OSError:
                return                                # socket closed (exit)
            try:
                with c:
                    c.settimeout(2)
                    if c.recv(16).startswith(b"show"):
                        self.call(self.show_window)
            except OSError:
                continue                              # one slow connection must not kill the listener

    # ------------------------------------------------------------------ interface
    def _show_splash(self):
        """Short welcome window on startup: SamirBeam — made by Samir."""
        try:
            self.root.withdraw()
            sp = tk.Toplevel(self.root, bg=T.BG)
            sp.overrideredirect(True)
            sp.attributes("-topmost", True)
            try:
                sp.attributes("-alpha", 0.0)
            except tk.TclError:
                pass
            w, h = 460, 390
            sw, sh = sp.winfo_screenwidth(), sp.winfo_screenheight()
            sp.geometry(f"{w}x{h}+{(sw - w) // 2}+{(sh - h) // 2}")
            frame = tk.Frame(sp, bg=T.BG, highlightthickness=1, highlightbackground=T.ACCENT_LINE)
            frame.pack(fill="both", expand=True)
            # 5.4: letters drop one by one from above, a light band sweeps, a glowing beam opens below (silent)
            cv = tk.Canvas(frame, width=w - 2, height=h - 40, bg=T.BG, highlightthickness=0)
            cv.pack(fill="both", expand=True)
            fonts = {}

            def font_for(size, bold=True):
                k = (size, bold)
                if k not in fonts:
                    fonts[k] = tkfont.Font(family=T.FONT, size=size, weight="bold" if bold else "normal")
                return fonts[k]

            self._splash = fx.Splash(cv, w - 2, h - 40, T.BG, T.TEXT, T.ACCENT, T.MUTED, font_for,
                                     lambda ch, size: font_for(size).measure(ch),
                                     tr("Uzaqdan idarə, bir toxunuşla", "Remote control, one tap away"),
                                     cy=72)
            self._splash.start()
            fx.play(fx.OPEN)                       # 5.9: opening sound ("Cosmic gate family")
            anim = fx.anim_on()
            tk.Label(frame, text=tr("Samir tərəfindən hazırlanıb", "Made by Samir"), bg=T.BG, fg=T.GRAY,
                     font=(T.FONT, 8)).pack(side="bottom", pady=10)

            def fade_in(a=0.0):
                try:
                    sp.attributes("-alpha", min(a, 1.0))
                except tk.TclError:
                    return
                if a < 1.0:
                    sp.after(20, lambda: fade_in(a + 0.12))

            def finish():
                try:
                    sp.destroy()
                except tk.TclError:
                    pass
                try:
                    self.root.deiconify()
                    self.root.lift()
                except tk.TclError:
                    pass

            fade_in()
            sp.after(int(fx.SPLASH_SECS * 1000) + 300 if anim else 700, finish)
            sp.bind("<Button-1>", lambda e: finish())
        except Exception:
            try:
                self.root.deiconify()
            except Exception:
                pass

    def _set_window_icon(self):
        try:
            from PIL import ImageTk
            from .tray import make_icon_image
            self._icon = ImageTk.PhotoImage(make_icon_image(size=64))
            self.root.iconphoto(True, self._icon)
        except Exception:
            pass

    def _build(self):
        root = self.root
        body = tk.Frame(root, bg=T.BG)
        body.pack(fill="both", expand=True)

        # --- left icon rail (P3)
        rail = tk.Frame(body, bg=T.PANEL, width=66)
        rail.pack(side="left", fill="y")
        rail.pack_propagate(False)
        try:
            from PIL import ImageTk
            from .tray import make_icon_image
            self._rail_logo = ImageTk.PhotoImage(make_icon_image(size=38))
            tk.Label(rail, image=self._rail_logo, bg=T.PANEL).pack(pady=(16, 20))
        except Exception:
            tk.Label(rail, text="S", bg=T.ACCENT, fg=T.ACCENT_DARK, font=(T.FONT, 15, "bold"),
                     width=2).pack(pady=(16, 20))

        def rail_icon(sym, cmd, active=False):
            b = tk.Label(rail, text=sym, bg=T.PANEL, fg=(T.ACCENT if active else T.MUTED),
                         font=(T.FONT, 16), cursor="hand2", pady=10)
            b.pack(fill="x")
            b.bind("<Button-1>", cmd)
            return b

        rail_icon("⬛", lambda e: None, active=True)
        rail_icon("⚙", lambda e: SettingsDialog(self))
        rail_icon("☰", self._main_menu)
        T.button(rail, "EN" if get_lang() == "az" else "AZ", self.switch_lang, "panel",
                 font=(T.FONT, 8, "bold"), padx=6, pady=2).pack(side="bottom", pady=14)

        # --- main area (dashboard)
        main = tk.Frame(body, bg=T.BG)
        main.pack(side="left", fill="both", expand=True)
        htop = tk.Frame(main, bg=T.BG)
        htop.pack(fill="x", padx=20, pady=(16, 2))
        T.brand(htop, 17).pack(side="left")
        T.label(htop, f"v{APP_VERSION}" + ("  · ADMIN" if winutil.is_admin() else ""), 8,
                color=T.GRAY, bg=T.BG).pack(side="left", padx=8)
        self.lbl_name = T.label(main, "", 9, color=T.MUTED, bg=T.BG)
        self.lbl_name.pack(anchor="w", padx=20)

        # stat cards
        stats = tk.Frame(main, bg=T.BG)
        stats.pack(fill="x", padx=16, pady=(12, 6))

        def stat_tile(title):
            card = T.card(stats)
            card.pack(side="left", expand=True, fill="x", padx=4)
            T.label(card, title, 8, color=T.MUTED, bg=T.CARD).pack(anchor="w", padx=12, pady=(10, 0))
            val = T.label(card, "", 15, True, bg=T.CARD)
            val.pack(anchor="w", padx=12, pady=(0, 10))
            return val

        self.stat_share = stat_tile(tr("Paylaşım", "Sharing"))
        self.stat_count = stat_tile(tr("Cihazlar", "Devices"))
        ipc = T.card(stats, line=T.ACCENT_LINE)
        ipc.pack(side="left", expand=True, fill="x", padx=4)
        T.label(ipc, tr("Ünvanın", "Your address"), 8, color=T.MUTED, bg=T.CARD).pack(anchor="w", padx=12, pady=(10, 0))
        iprow = tk.Frame(ipc, bg=T.CARD)
        iprow.pack(anchor="w", fill="x", padx=12, pady=(0, 10))
        self.lbl_ip = T.label(iprow, "", 14, True, bg=T.CARD)
        self.lbl_ip.pack(side="left")
        T.button(iprow, tr("Kopyala", "Copy"), self.copy_ip, "dark", font=(T.FONT, 8, "bold"),
                 padx=6, pady=1).pack(side="right")
        self.lbl_ip_hint = T.label(main, "", 8, color=T.ORANGE, bg=T.BG, wraplength=600, justify="left")
        self.lbl_ip_hint.pack(anchor="w", padx=20)

        # host control strip (card)
        hostbar = T.card(main)
        hostbar.pack(fill="x", padx=16, pady=(8, 6))
        sw = tk.Frame(hostbar, bg=T.CARD)
        sw.pack(fill="x", padx=14, pady=(10, 0))
        T.label(sw, tr("Uzaqdan girişə icazə", "Allow remote access"), 10, True, bg=T.CARD).pack(side="left")
        self.switch = tk.Label(sw, text="", font=(T.FONT, 9, "bold"), fg="white", padx=10, pady=3,
                               cursor="hand2")
        self.switch.pack(side="right")
        self.switch.bind("<Button-1>", lambda e: self.toggle_host())
        self.lbl_host = T.label(hostbar, "", 9, bg=T.CARD, wraplength=600, justify="left")
        self.lbl_host.pack(anchor="w", padx=14, pady=(4, 0))
        botrow = tk.Frame(hostbar, bg=T.CARD)
        botrow.pack(fill="x", padx=14, pady=(6, 10))
        self.lbl_mode = T.label(botrow, "", 9, color=T.MUTED, bg=T.CARD)
        self.lbl_mode.pack(side="left")
        self.pw_btn = T.button(botrow, "", self.change_password, "dark", font=(T.FONT, 9, "bold"),
                               padx=10, pady=3)
        self.pw_btn.pack(side="right")

        # connect strip
        conn = tk.Frame(main, bg=T.BG)
        conn.pack(fill="x", padx=20, pady=(6, 4))
        T.label(conn, tr("Uzaq ünvan:", "Remote address:"), 9, color=T.MUTED, bg=T.BG).pack(side="left", padx=(0, 8))
        self.addr = T.entry(conn, 24, font_size=12)
        self.addr.pack(side="left", ipady=4)
        self.addr.bind("<Return>", lambda e: self.connect_from_bar())
        T.button(conn, tr("Qoşul  →", "Connect  →"), self.connect_from_bar).pack(side="left", padx=6)

        # devices header + grid
        head = tk.Frame(main, bg=T.BG)
        head.pack(fill="x", padx=18, pady=(10, 6))
        T.label(head, tr("Cihazlarım", "My devices"), 12, True, bg=T.BG).pack(side="left")
        T.button(head, tr("+ Telefon", "+ Phone"), lambda: PhoneDialog(self), "dark",
                 font=(T.FONT, 9, "bold"), padx=8, pady=3).pack(side="right")
        T.button(head, tr("+ Kompüter", "+ Computer"), self.add_pc, "dark", font=(T.FONT, 9, "bold"),
                 padx=8, pady=3).pack(side="right", padx=6)

        wrap = tk.Frame(main, bg=T.BG)
        wrap.pack(fill="both", expand=True, padx=12)
        self.canvas = tk.Canvas(wrap, bg=T.BG, highlightthickness=0)
        sb = tk.Scrollbar(wrap, orient="vertical", command=self.canvas.yview)
        self.canvas.configure(yscrollcommand=sb.set)
        sb.pack(side="right", fill="y")
        self.canvas.pack(side="left", fill="both", expand=True)
        self.grid = tk.Frame(self.canvas, bg=T.BG)
        self.grid_id = self.canvas.create_window((0, 0), window=self.grid, anchor="nw")
        self.grid.bind("<Configure>", lambda e: self.canvas.configure(scrollregion=self.canvas.bbox("all")))
        self.canvas.bind("<Configure>", self._on_canvas_resize)
        root.bind_all("<MouseWheel>", self._on_wheel, add="+")

        self.statusbar = tk.Label(root, text=tr("Hazır", "Ready"), bg=T.PANEL, fg=T.MUTED, anchor="w",
                                  font=(T.FONT, 9), padx=14, pady=5)
        self.statusbar.pack(fill="x", side="bottom")
        self.update_host_panel()
        self.addr.focus_set()

    def _main_menu(self, e):
        m = tk.Menu(self.root, tearoff=0)
        m.add_command(label=tr("Ayarlar", "Settings"), command=lambda: SettingsDialog(self))
        m.add_command(label=tr("Gələn fayllar qovluğunu aç", "Open the incoming files folder"), command=self.open_inbox)
        m.add_command(label=tr("Kompüter əlavə et…", "Add computer…"), command=self.add_pc)
        m.add_command(label=tr("Android telefon əlavə et…", "Add Android phone…"), command=lambda: PhoneDialog(self))
        m.add_command(label=tr("📱 Telefonu avtomatik qur (USB)…", "📱 Set up the phone automatically (USB)…"),
                      command=lambda: adb_setup.open_dialog(self))
        m.add_command(label=tr("Komponentləri yoxla (Firewall, Tailscale…)", "Check components (Firewall, Tailscale…)"),
                      command=lambda: setup_check.run_check(self, manual=True))
        m.add_separator()
        m.add_command(label=tr("Haqqında", "About"), command=self.about)
        m.add_command(label=tr("Çıxış", "Exit"), command=self.quit)
        m.tk_popup(e.x_root, e.y_root)

    # ------------------------------------------------------------------ 6.5: component check
    SETUP_TEXT = {
        "firewall": ("Windows Firewall icazəsi — digər cihazlar bu kompüterə qoşula bilsin (bir dəfə \"Bəli\" soruşulacaq)",
                     "Windows Firewall rule — so other devices can connect to this computer (you'll be asked \"Yes\" once)"),
        "tailscale": ("Tailscale — internet üzərindən qoşulmaq üçün şəbəkə (rəsmi quraşdırıcı yüklənəcək, ~30 MB)",
                      "Tailscale — the network used to connect over the internet (the official installer will be downloaded, ~30 MB)"),
        "shortcut": ("Masaüstündə və Start menyusunda SamirBeam qısayolu",
                     "SamirBeam shortcut on the desktop and in the Start menu"),
        "decoder": ("Telefon videosu üçün dekoder (PyAV/ffmpeg) — QURASDIR.bat-ı yenidən işə sal",
                    "Decoder for phone video (PyAV/ffmpeg) — run QURASDIR.bat again"),
    }

    def _setup_report(self, text):
        messagebox.showinfo(APP_NAME, text, parent=self.root)

    def _setup_offer(self, todo):
        lines = "\n".join("• " + tr(*self.SETUP_TEXT[k]) for k in todo)
        if not messagebox.askyesno(APP_NAME, tr("Bu kompüterdə SamirBeam üçün bunlar çatışmır:\n\n",
                                                "SamirBeam is missing these on this computer:\n\n") + lines
                                   + tr("\n\nİndi avtomatik qurulsun?", "\n\nSet them up automatically now?"),
                                   parent=self.root):
            skip = sorted(set(self.settings["setup_skip"] or ()) | set(todo))
            self.settings.set(setup_skip=skip)
            self.set_status(tr("Komponentlər qurulmadı — menyu ☰ → \"Komponentləri yoxla\" ilə sonra qura bilərsən.",
                               "Components not set up — you can do it later via menu ☰ → \"Check components\"."), T.MUTED)
            return
        threading.Thread(target=self._setup_fix, args=(todo,), daemon=True, name="setup-fix").start()

    def _setup_fix(self, todo):
        done, failed = [], []
        for k in todo:
            if k == "firewall":
                self.call(self.set_status, tr("Firewall icazəsi əlavə edilir — \"Bəli\" bas…",
                                              "Adding the Firewall rule — press \"Yes\"…"), T.TEXT)
                (done if setup_check.fix_firewall() else failed).append(k)
            elif k == "tailscale":
                def prog(got, total):
                    pct = f" {got * 100 // total}%" if total else ""
                    self.call(self.set_status, tr("Tailscale yüklənir…", "Downloading Tailscale…") + pct, T.TEXT)
                ok, why = setup_check.install_tailscale(prog)
                (done if ok else failed).append(k)
                if ok:
                    self.call(self._setup_report, tr(
                        "Tailscale quraşdırıcısı açıldı. Qurulandan sonra saatın yanındakı Tailscale ikonuna bas və "
                        "DİGƏR cihazlardakı eyni hesabla daxil ol.",
                        "The Tailscale installer opened. After it's installed, click the Tailscale icon next to the "
                        "clock and sign in with the SAME account as your other devices."))
            elif k == "shortcut":
                (done if setup_check.fix_shortcut() else failed).append(k)
            else:
                failed.append(k)                        # decoder: only the installer can add it
        skip = [k for k in (self.settings["setup_skip"] or ()) if k not in done]
        self.settings.set(setup_skip=skip)
        if failed:
            msg = tr("Alınmadı: ", "Didn't work: ") + ", ".join(failed) + tr(
                " — sonra menyu ☰ → \"Komponentləri yoxla\" ilə yenidən yoxla.",
                " — try again later via menu ☰ → \"Check components\".")
            self.call(self.set_status, msg, T.ACCENT)
        else:
            self.call(self.set_status, tr("✔ Komponentlər quruldu.", "✔ Components set up."), T.GREEN)

    def about(self):
        messagebox.showinfo(APP_NAME, f"{APP_NAME} v{APP_VERSION}\n\n" + tr(
                            "Öz kompüterlərini və Android telefonunu internet üzərindən idarə etmək üçün.\n"
                            "Şəbəkə: Tailscale. Telefon: scrcpy.",
                            "Control your own computers and Android phone over the internet.\n"
                            "Network: Tailscale. Phone: scrcpy."), parent=self.root)

    def set_status(self, text, color=None):
        self.statusbar.config(text=text, fg=color or T.MUTED)

    # ------------------------------------------------------------------ kartlar
    def _on_canvas_resize(self, e):
        self.canvas.itemconfig(self.grid_id, width=e.width)
        cols = max(1, e.width // 230)
        if cols != self.cols:
            self.cols = cols
            self.refresh_cards()

    def _on_wheel(self, e):
        try:
            if e.widget.winfo_toplevel() is self.root:
                self.canvas.yview_scroll(int(-e.delta / 120), "units")
        except Exception:
            pass

    def switch_lang(self):
        new = "en" if get_lang() == "az" else "az"
        self.settings.set(lang=new)
        set_lang(new)
        for w in self.root.winfo_children():   # rebuild the window in the new language
            w.destroy()
        self._build()
        self.refresh_cards()

    def refresh_cards(self):
        for w in self.grid.winfo_children():
            w.destroy()
        self.cards.clear()
        items = self.store.snapshot()
        if hasattr(self, "stat_count"):
            self.stat_count.config(text=str(len(items)))
        if not items:
            T.label(self.grid, tr("Hələ heç bir cihaz yoxdur.\n\nYuxarıda qarşı kompüterin Tailscale "
                    "IP-sini yazıb \"Qoşul\" bas,\nvə ya \"+ Android telefon\" ilə telefon əlavə et.",
                    "No devices yet.\n\nEnter the other computer's Tailscale IP above and press \"Connect\",\n"
                    "or add a phone with \"+ Android phone\"."),
                    10, color=T.MUTED, bg=T.BG, justify="left").grid(padx=8, pady=20, sticky="w")
            return
        for c in range(self.cols):
            self.grid.columnconfigure(c, weight=1, uniform="col")
        for i, it in enumerate(items):
            self._make_card(it).grid(row=i // self.cols, column=i % self.cols, padx=6, pady=6, sticky="nsew")

    def _make_card(self, it):
        card = T.card(self.grid, cursor="hand2")
        scr = tk.Frame(card, bg=T.SCREEN, height=96)
        scr.pack(fill="x", padx=10, pady=(10, 6))
        scr.pack_propagate(False)
        icon = tk.Label(scr, text="📱" if self._is_phone(it) else "🖥",
                        bg=T.SCREEN, fg=T.TEXT,
                        font=(T.FONT, 30))
        icon.pack(expand=True)
        st_row = tk.Frame(card, bg=T.CARD)
        st_row.pack(fill="x", padx=12)
        color, text = self._status_look(it["id"])
        dot = tk.Label(st_row, text="●", bg=T.CARD, fg=color, font=(T.FONT, 10))
        dot.pack(side="left")
        st = tk.Label(st_row, text=text, bg=T.CARD, fg=T.MUTED, font=(T.FONT, 8))
        st.pack(side="left", padx=(2, 0))
        name = tk.Label(card, text=it["name"], bg=T.CARD, fg=T.TEXT, font=(T.FONT, 11, "bold"), anchor="w")
        name.pack(fill="x", padx=12)
        default_port = 5900 if it["type"] == "pc" else None
        addr = it["host"] + ("" if it["port"] == default_port else f":{it['port']}")
        lock = "  🔒" if it.get("pw") else ""
        sub = tk.Label(card, text=addr + lock, bg=T.CARD, fg=T.MUTED, font=(T.FONT, 9), anchor="w")
        sub.pack(fill="x", padx=12)
        when = tk.Label(card, text=ago(it.get("last")), bg=T.CARD, fg=T.MUTED, font=(T.FONT, 8), anchor="w")
        when.pack(fill="x", padx=12, pady=(0, 10))

        colored = (card, st_row, dot, st, name, sub, when)

        def hover(on):
            for wdg in colored:
                wdg.config(bg=T.CARD_HOVER if on else T.CARD)

        for wdg in (card, scr, icon, st_row, dot, st, name, sub, when):
            wdg.bind("<Button-1>", lambda e, i=it["id"]: self.connect_item(i))
            wdg.bind("<Button-3>", lambda e, i=it["id"]: self._card_menu(e, i))
            wdg.bind("<Enter>", lambda e: hover(True))
            wdg.bind("<Leave>", lambda e: hover(False))
        self.cards[it["id"]] = (dot, st)
        return card

    def _status_look(self, item_id):
        state = self.status.get(item_id)
        color, text = STATUS_LOOK[state]
        text = tr(*text)
        reason = self.reasons.get(item_id)
        if state == "offline" and reason in REASONS:
            text = tr("Oflayn — ", "Offline — ") + reason_info(reason)[0] + tr("  (sağ klik → Niyə?)", "  (right-click → Why?)")
        batt = self.battery.get(item_id)
        if state in ("online", "busy") and batt:
            text += f"  ·  {'⚡' if batt[1] else '🔋'} {batt[0]}%"
        return color, text

    def _set_status(self, item_id, state, reason=None):
        self.status[item_id] = state
        self.reasons[item_id] = reason
        w = self.cards.get(item_id)
        if w:
            color, text = self._status_look(item_id)
            try:
                w[0].config(fg=color)
                w[1].config(text=text)
            except tk.TclError:
                pass

    def _card_menu(self, e, item_id):
        it = self.store.get(item_id)
        if not it:
            return
        m = tk.Menu(self.root, tearoff=0)
        m.add_command(label=tr("Qoşul", "Connect"), command=lambda: self.connect_item(item_id))
        if self.status.get(item_id) == "offline" and it["type"] == "pc":
            m.add_command(label=tr("Niyə oflayn? (yoxla)", "Why offline? (check)"), command=lambda: self.diagnose(item_id))
        m.add_command(label=tr("Adını dəyiş…", "Rename…"), command=lambda: self.rename(item_id))
        if it["type"] == "pc":
            m.add_command(label=tr("Ünvanı dəyiş…", "Change address…"), command=lambda: self.change_address(item_id))
        else:
            m.add_command(label=tr("Telefon ayarları…", "Phone settings…"), command=lambda: PhoneDialog(self, it))
        if it.get("pw"):
            m.add_command(label=tr("Yadda saxlanan şifrəni sil", "Forget saved password"), command=lambda: self.forget_pw(item_id))
        if it["type"] == "pc":                     # 6.3: set the type by hand (icon + texts)
            if self._is_phone(it):
                m.add_command(label=tr("🖥  Bu kompüterdir (ikonu dəyiş)", "🖥  This is a computer (change icon)"),
                              command=lambda: self._set_kind(item_id, "windows"))
            else:
                m.add_command(label=tr("📱  Bu telefondur (ikonu dəyiş)", "📱  This is a phone (change icon)"),
                              command=lambda: self._set_kind(item_id, "android"))
        m.add_separator()
        m.add_command(label=tr("Siyahıdan sil", "Remove from list"), command=lambda: self.delete_item(item_id))
        m.tk_popup(e.x_root, e.y_root)

    @staticmethod
    def _is_phone(it):
        """6.3: is this device a phone? Learned type (os) first, otherwise a guess from the name
        (a phone saved before it was ever seen online has no stored type)."""
        if not it:
            return False
        if it.get("type") == "phone" or it.get("os") == "android":
            return True
        if it.get("os") == "windows":
            return False
        return looks_like_phone(it.get("name"))

    def _set_kind(self, item_id, os_name):
        self.store.update(item_id, os=os_name)
        self.refresh_cards()

    def offline_help(self, reason, phone=False):
        if phone and reason in ("refused", "timeout", "unreachable"):
            title, text = reason_text(reason, True, tr)          # 6.3: phone-specific reasons
        else:
            title, text = reason_info(reason)
        extra = ""
        if not any(ip.startswith("100.") for ip in self.ips):
            extra = tr("\n\n⚠ BU kompüterdə Tailscale IP-si (100.x) yoxdur — Tailscale-i aç və "
                       "qoşul. Bu da səbəb ola bilər.",
                       "\n\n⚠ THIS computer has no Tailscale IP (100.x) — open Tailscale and "
                       "connect. That could also be the reason.")
        return title, text + extra

    def diagnose(self, item_id):
        it = self.store.get(item_id)
        if not it:
            return
        self.set_status(f"{it['name']} " + tr("yoxlanılır…", "checking…"), T.TEXT)

        def work():
            state, reason, _info = probe(it["host"], it["port"], timeout=4)
            self.call(self._set_status, item_id, state, reason)
            if state == "offline":
                title, text = self.offline_help(reason, self._is_phone(it))
                self.call(messagebox.showwarning, APP_NAME,
                          f"{it['name']}  ({it['host']}:{it['port']})\n\n{title}\n\n{text}")
                self.call(self.set_status, f"{it['name']}: {title}", T.ORANGE)
            else:
                self.call(self.set_status, f"{it['name']} " + tr("onlayndır — qoşula bilərsən.", "is online — you can connect."), T.GREEN)

        threading.Thread(target=work, daemon=True).start()

    def rename(self, item_id):
        it = self.store.get(item_id)
        new = ask_text(self.root, tr("Adını dəyiş", "Rename"), tr("Yeni ad:", "New name:"), it["name"])
        if new and new.strip():
            self.store.update(item_id, name=new.strip())
            self.refresh_cards()

    def change_address(self, item_id):
        it = self.store.get(item_id)
        initial = it["host"] + ("" if it["port"] == 5900 else f":{it['port']}")
        r = ask_address(self.root, tr("Ünvanı dəyiş", "Change address"), initial)
        if r:
            self.store.update(item_id, host=r[0], port=r[1])
            self.status.pop(item_id, None)
            self.refresh_cards()
            self.ping_wake.set()

    def forget_pw(self, item_id):
        self.store.update(item_id, pw=None)
        self.refresh_cards()

    def delete_item(self, item_id):
        it = self.store.get(item_id)
        if it and messagebox.askyesno(APP_NAME, f"\"{it['name']}\" siyahıdan silinsin?", parent=self.root):
            self.store.remove(item_id)
            self.refresh_cards()

    def add_pc(self):
        r = ask_address(self.root, tr("Kompüter əlavə et", "Add computer"))
        if not r:
            return
        name = ask_text(self.root, tr("Kompüter əlavə et", "Add computer"), tr("Ad (məsələn \"Sex kompüteri\"):", "Name (e.g. \"Workshop PC\"):"), r[0])
        self.store.add("pc", r[0], r[1], name=(name or "").strip() or r[0])
        self.refresh_cards()
        self.ping_wake.set()

    # ------------------------------------------------------------------ live status
    def _pinger(self):
        pool = concurrent.futures.ThreadPoolExecutor(max_workers=8)

        def check(it):
            try:
                _check(it)
            except Exception as ex:              # one device's error must not kill the whole check
                log_error(f"pinger {it.get('host')}: {ex!r}")

        def _check(it):
            if it["type"] == "pc":
                state, reason, info = probe(it["host"], it["port"], timeout=2.5)
                if info and not info.get("phone") and it.get("os") is None:
                    self.store.update(it["id"], os="windows")       # 6.3: learned: it's a computer
                if info and info.get("phone"):
                    b = info.get("battery")
                    self.battery[it["id"]] = (b, bool(info.get("charging"))) if isinstance(b, int) and b >= 0 else None
                    if it.get("os") != "android":
                        self.store.update(it["id"], os="android")
                        self.call(self.refresh_cards)
            else:
                state = "online" if phone.port_open(it["host"], it["port"], 2.0) else "offline"
                reason = None
            self.call(self._set_status, it["id"], state, reason)

        while not self.quitting:
            try:
                items = self.store.snapshot()
                list(pool.map(check, items))
            except Exception as ex:               # before: the thread died and the cards never updated again
                log_error(f"pinger: {ex!r}")
            self.ping_wake.wait(PING_EVERY)
            self.ping_wake.clear()

    # ------------------------------------------------------------------ this computer (server)
    def _refresh_ips(self):
        ips = local_ips()
        if ips != self.ips:
            self.ips = ips
            self.update_host_panel()
        self.root.after(30000, self._refresh_ips)

    def copy_ip(self):
        if self.ips:
            self.root.clipboard_clear()
            self.root.clipboard_append(self.ips[0])
            self.set_status(f"{self.ips[0]} " + tr("kopyalandı.", "copied."))

    def start_host(self):
        self.stop_host()
        self.host_error = None
        if self.settings["host_enabled"]:
            try:
                from .platform_io import MssCapture, PynputInput
                self.host = HostServer(self.settings.host_settings, HostBridge(self), MssCapture,
                                       PynputInput, self.settings["port"])
                self.host.start()
            except OSError as ex:
                self.host = None
                self.host_error = tr(f"Port {self.settings['port']} açıla bilmədi — SamirBeam-ın başqa nüsxəsi "
                                   f"(exe və ya köhnə versiya) və ya başqa proqram (VNC) onu tutub. ({ex.strerror or ex})",
                                   f"Port {self.settings['port']} couldn't be opened — another copy of SamirBeam "
                                   f"(exe or an old version) or another program (VNC) holds it. ({ex.strerror or ex})")
            except ImportError as ex:
                self.host = None
                self.host_error = tr(f"Lazımi kitabxana yoxdur: {ex.name}. QURASDIR.bat-ı yenidən işə sal.",
                                   f"A required library is missing: {ex.name}. Run QURASDIR.bat again.")
        self.update_host_panel()

    def stop_host(self):
        if self.host:
            self.host.stop()
            self.host = None

    def toggle_host(self):
        self.settings.set(host_enabled=not self.settings["host_enabled"])
        self.start_host()

    def change_password(self):
        pw = set_password_dialog(self.root)
        if pw:
            self.settings.set_password(pw)
            self.update_host_panel()
            self.set_status(tr("Şifrə yeniləndi.", "Password updated."), T.GREEN)

    def update_host_panel(self):
        s = self.settings
        self.lbl_name.config(text=s.display_name)
        if self.ips:
            self.lbl_ip.config(text=self.ips[0])
            hint = "" if self.ips[0].startswith("100.") else \
                tr("Tailscale IP-si tapılmadı. İnternet üzərindən qoşulmaq üçün Tailscale-i qur və aç.", "No Tailscale IP found. To connect over the internet, install and enable Tailscale.")
        else:
            self.lbl_ip.config(text="—")
            hint = tr("Şəbəkə tapılmadı.", "No network found.")
        self.lbl_ip_hint.config(text=hint)

        on = bool(s["host_enabled"])
        self.switch.config(text=tr("AÇIQ", "ON") if on else tr("BAĞLI", "OFF"), bg=T.GREEN if on else T.GRAY)
        if hasattr(self, "stat_share"):
            self.stat_share.config(text=tr("Açıq", "On") if on else tr("Bağlı", "Off"),
                                   fg=T.GREEN if on else T.MUTED)
        needs_pw = s["mode"] != MODE_ASK
        if not on:
            text, color, tray_state = tr("Heç kim bu kompüterə qoşula bilməz.", "No one can connect to this computer."), T.MUTED, "off"
        elif self.host_error:
            text, color, tray_state = self.host_error, T.ACCENT, "off"
        elif self.host_session:
            text, color, tray_state = "● " + self.host_session + tr(" bu kompüteri idarə edir", " is controlling this computer"), T.ACCENT, "active"
        elif needs_pw and not s.has_password:
            text, color, tray_state = tr("Şifrə təyin edilməyib — hələ heç kim qoşula bilməz.", "No password set — no one can connect yet."), T.ORANGE, "idle"
        else:
            text, color, tray_state = tr("Qoşulmaları gözləyir (port ", "Waiting for connections (port ") + str(s["port"]) + ").", T.GREEN, "idle"
        self.lbl_host.config(text=text, fg=color)
        self.lbl_mode.config(text=tr("Qayda: ", "Mode: ") + mode_text(s["mode"]))
        if s.has_password:
            self.pw_btn.config(text=tr("🔒  Şifrəni dəyiş", "🔒  Change password"), bg=T.CARD)
        else:
            self.pw_btn.config(text=tr("⚠  Şifrə təyin et", "⚠  Set password"), bg=T.ORANGE if needs_pw else T.CARD)
        if hasattr(self, "tray"):
            self.tray.set_state(tray_state)

    def on_host_session(self, name):
        """5.2: a short drop (same/new session within ≤2.5 s) isn't shown as "left → connected again":
        the strip stays in place, the notification and sound aren't repeated."""
        job = getattr(self, "_host_end_job", None)
        if name:
            continuing = job is not None
            if job is not None:
                try:
                    self.root.after_cancel(job)
                except tk.TclError:
                    pass
                self._host_end_job = None
            same = continuing and self.host_session == name and self.banner is not None
            self.host_session = name
            if not same:
                if self.banner:
                    self.banner.close()
                self.banner = ActiveBanner(self.root, name, self.kick_host, animate=not continuing)
            if not continuing:
                fx.play(fx.INCOMING)
                self.tray.notify(f"{name} " + tr("bu kompüterə qoşuldu.", "connected to this computer."))
            self.update_host_panel()
            return
        if job is not None or self.host_session is None:
            return
        self._host_end_job = self.root.after(2500, self._host_session_gone)

    def _host_session_gone(self):
        self._host_end_job = None
        if self.host and self.host.active_name:          # a new session started meanwhile — the strip stays
            self.host_session = self.host.active_name
            self.update_host_panel()
            return
        self.host_session = None
        if self.banner:
            self.banner.close()
            self.banner = None
        fx.play(fx.BYE)
        self.update_host_panel()

    def kick_host(self):
        if self.banner:                      # 5.2: remove the strip right away (without waiting 2.5 s)
            self.banner.close()
            self.banner = None
        if self.host:
            threading.Thread(target=self.host.kick, daemon=True, name="kick").start()

    def on_files_received(self, folder, count, errors):
        text = tr(f"{count} fayl gəldi → {folder}", f"{count} files received → {folder}")
        if errors:
            text += tr("\nXəta: ", "\nError: ") + str(errors[0])
        Toast(self.root, tr("📥 Fayl qəbul edildi", "📥 File received"), text, tr("Qovluğu aç", "Open folder"), lambda: winutil.open_folder(folder))

    def open_inbox(self):
        os.makedirs(self.settings.inbox, exist_ok=True)
        winutil.open_folder(self.settings.inbox)

    def autostart_enabled(self):
        return winutil.get_autostart()

    # ------------------------------------------------------------------ 5.1: Administrator mode
    def admin_mode_enabled(self):
        if not hasattr(self, "_admin_mode"):
            self._admin_mode = winutil.admin_mode_enabled()
        return self._admin_mode

    def set_admin_mode(self, on):
        if on:
            if not messagebox.askyesno(
                    APP_NAME,
                    tr("Administrator rejimi:\n\n"
                       "• Task Manager, quraşdırıcılar və digər admin pəncərələri uzaqdan idarə olunacaq.\n"
                       "• SamirBeam Windows açılanda admin kimi özü başlayacaq.\n"
                       "• İndi UAC bir dəfə \"Bəli\" soruşacaq, sonra proqram admin kimi yenidən açılacaq.\n\n"
                       "Davam edim?",
                       "Administrator mode:\n\n"
                       "• Task Manager, installers and other admin windows can be controlled remotely.\n"
                       "• SamirBeam will start as admin with Windows.\n"
                       "• UAC will ask \"Yes\" once now, then the app restarts as admin.\n\n"
                       "Continue?"), parent=self.root):
                return
        ok = winutil.set_admin_mode(on)
        if not ok:
            messagebox.showerror(APP_NAME, tr("Alınmadı (UAC-da \"Xeyr\" basıldı və ya Windows icazə vermədi).",
                                             "Failed (\"No\" was pressed in UAC or Windows refused)."),
                                 parent=self.root)
            return
        self._admin_mode = on
        if on:
            if winutil.restart_as_admin():
                self.set_status(tr("Admin kimi yenidən açılır…", "Restarting as admin…"), T.GREEN)
                self.root.after(300, self.quit)
        else:
            try:
                winutil.set_autostart(True)       # restore normal autostart
            except OSError:
                pass
            messagebox.showinfo(APP_NAME, tr("Administrator rejimi söndürüldü. Proqramı bağlayıb yenidən aç.", "Administrator mode turned off. Close and reopen the app."),
                                parent=self.root)

    def apply_settings(self, name, mode, port, inbox, tray_on_close, clipboard, autostart):
        restart = port != self.settings["port"]
        self.settings.set(name=name, mode=mode, port=port, inbox=inbox,
                          tray_on_close=tray_on_close, clipboard=clipboard)
        try:
            if not self.admin_mode_enabled():      # in admin mode the scheduled task starts it
                winutil.set_autostart(autostart)
        except OSError as ex:
            messagebox.showerror(APP_NAME, tr("Avtomatik başlama ayarlanmadı:\n", "Couldn't set up autostart:\n") + str(ex), parent=self.root)
        if restart or self.host_error:
            self.start_host()
        self.update_host_panel()
        self.set_status(tr("Ayarlar yadda saxlandı.", "Settings saved."), T.GREEN)

    # ------------------------------------------------------------------ clipboard
    def _read_clip(self):
        try:
            return self.root.clipboard_get()
        except tk.TclError:
            return None

    def _clip_poll(self):
        if self.quitting:
            return
        self.sync_clipboard_now()
        self.root.after(700, self._clip_poll)

    def sync_clipboard_now(self):
        if not self.settings["clipboard"]:
            return
        t = self._read_clip()
        if t is None or t == self.clip_last:
            return
        self.clip_last = t
        if len(t.encode("utf-8", "replace")) <= CLIPBOARD_MAX:
            self._broadcast_clip(t, None)

    def _broadcast_clip(self, text, source):
        for v in self.viewers:
            if v is not source and v.alive:
                v.sess.send_clipboard(text)
        if source != "host" and self.host:
            self.host.push_clipboard(text)

    def on_remote_clipboard(self, text, source):
        if not self.settings["clipboard"] or text == self.clip_last:
            return
        self.clip_last = text
        try:
            self.root.clipboard_clear()
            self.root.clipboard_append(text)
        except tk.TclError:
            return
        self._broadcast_clip(text, source)

    # ------------------------------------------------------------------ connecting to a computer
    def connect_from_bar(self):
        text = self.addr.get().strip()
        if not text:
            self.addr.focus_set()
            return
        try:
            host, port = parse_address(text)
        except ValueError:
            messagebox.showerror(APP_NAME, tr("Ünvan düzgün deyil. Məsələn: 100.101.102.103", "The address is invalid. Example: 100.101.102.103"), parent=self.root)
            return
        it = self.store.find("pc", host, port)
        self._connect_pc(host, port, it)

    def connect_item(self, item_id):
        it = self.store.get(item_id)
        if not it:
            return
        if it["type"] == "phone":
            self.connect_phone(it)
        else:
            self._connect_pc(it["host"], it["port"], it)

    def _connect_pc(self, host, port, item):
        if self.connecting:
            self.set_status(tr("Başqa qoşulma davam edir…", "Another connection is in progress…"), T.ORANGE)
            return
        for v in self.viewers:
            if v.alive and item and v.item.get("id") == item["id"]:
                v.win.deiconify()
                v.win.lift()
                return
        self.connecting = True
        label = item["name"] if item else host
        saved = unprotect_text(item["pw"]) if item and item.get("pw") else None
        self.set_status(f"{label} — " + tr("qoşulur…", "connecting…"), T.TEXT)
        threading.Thread(target=self._connect_worker, args=(host, port, item, saved, label),
                         daemon=True, name="connect").start()

    def _connect_worker(self, host, port, item, saved, label):
        state = {"pw": None, "remember": None, "error": None, "attempt": 0}
        can_save = winutil.can_protect()

        def get_pw(hello):
            if saved and state["attempt"] == 1:
                state["pw"] = saved
                return saved
            r = self.ask_blocking(lambda: PasswordDialog(self.root, label, can_save, state["error"]).result)
            if not r:
                return None
            state["pw"], state["remember"] = r
            return r[0]

        while True:
            state["attempt"] += 1
            bridge = Bridge(self)
            sess = ClientSession(host, port, bridge, use_tls=bool(self.settings["use_tls"]))
            try:
                sess.open(get_pw, self.settings.display_name,
                          on_waiting=lambda: self.call(self.set_status,
                                                       f"{label}: " + tr("qarşı tərəfin \"İcazə ver\" basması gözlənilir…", "waiting for the other side to press \"Allow\"…"),
                                                       T.ORANGE))
            except Cancelled:
                self.call(self._connect_end, tr("Ləğv edildi.", "Cancelled."))
                return
            except ConnectError as ex:
                if ex.code == "bad_pw" and state["attempt"] < 5:
                    if saved and state["attempt"] == 1 and item:
                        self.store.update(item["id"], pw=None)       # the saved password is outdated
                        self.call(self.refresh_cards)
                    state["error"] = tr("Şifrə səhvdir, yenidən yaz.", "Wrong password, type it again.")
                    continue
                self.call(self._connect_failed, label, ex.msg)
                return
            except (socket.timeout, TimeoutError):
                self.call(self._connect_failed, label, tr("Cavab gəlmədi (vaxt bitdi).", "No reply (timed out)."))
                return
            except OSError:
                _state, reason, _info = probe(host, port, timeout=4)
                is_ph = self._is_phone(item)
                title, text = self.offline_help(reason or "timeout", is_ph)
                lead = (tr("Telefona çatmaq olmadı: ", "Couldn't reach the phone: ") if is_ph
                        else tr("Kompüterə çatmaq olmadı: ", "Couldn't reach the computer: "))
                self.call(self._connect_failed, label, lead + f"{title}\n\n{text}")
                return
            except Exception as ex:
                self.call(self._connect_failed, label, str(ex))
                return
            self.call(self._connect_ok, host, port, item, sess, bridge, state)
            return

    def _connect_end(self, msg):
        self.connecting = False
        self.set_status(msg)

    def _connect_failed(self, label, msg):
        self.connecting = False
        self.set_status(f"{label}: " + tr("qoşulmaq alınmadı", "connection failed"), T.ACCENT)
        messagebox.showerror(APP_NAME, f"{label}\n\n{msg}", parent=self.root)

    def _connect_ok(self, host, port, item, sess, bridge, state):
        self.connecting = False
        if item is None or not self.store.get(item["id"]):
            name = sess.hello.get("name") or host
            item = self.store.add("pc", host, port, name=name)
        item = self.store.touch(item["id"], state["pw"], state["remember"])
        if sess.info.get("phone") and item.get("os") != "android":
            item = self.store.update(item["id"], os="android") or item
        elif not sess.info.get("phone") and item.get("os") is None:
            item = self.store.update(item["id"], os="windows") or item      # 6.3: learned: it's a computer
        self.set_status(tr("Qoşuldu: ", "Connected: ") + item['name'], T.GREEN)
        self.addr.delete(0, "end")
        self.viewers.append(Viewer(self, sess, bridge, item))
        self.refresh_cards()

    def relay_warning(self, label, where):
        Toast(self.root, tr("⚠ Bağlantı relay ilə gedir", "⚠ The connection goes through a relay"),
              tr(f"{label}: Tailscale birbaşa qoşula bilmədi, məlumat uzaq serverdən ({where or 'DERP'}) "
                 "keçir — buna görə gecikmə və donma ola bilər.\n"
                 "Kömək edə bilər: hər iki kompüterdə Tailscale-i yenidən başlat; mobil internet yox, "
                 "Wi-Fi/kabel işlət; routerdə UPnP-ni aç.",
                 f"{label}: Tailscale couldn't connect directly, data goes through a remote server ({where or 'DERP'}) "
                 "— so there may be lag and freezes.\n"
                 "What can help: restart Tailscale on both computers; use Wi-Fi/cable instead of mobile data; "
                 "enable UPnP on the router."), seconds=20)

    def viewer_closed(self, v):
        if v in self.viewers:
            self.viewers.remove(v)
        self.ping_wake.set()

    # ------------------------------------------------------------ automatic reconnect
    def begin_auto_reconnect(self, v):
        """Tries to silently reconnect a viewer whose network dropped to the same device.
        Returns True = attempt started (the viewer should show "reconnecting…")."""
        try:
            host, port = v.sess.host, v.sess.port
        except Exception:
            return False
        saved = None
        if v.item and v.item.get("pw"):
            try:
                saved = unprotect_text(v.item["pw"])
            except Exception:
                saved = None
        if saved is None:
            saved = getattr(v.sess, "last_pw", None)     # password typed in this session (not stored on disk)
        threading.Thread(target=self._reconnect_worker,
                         args=(host, port, v.item, saved, v.label, v),
                         daemon=True, name="reconnect").start()
        return True

    def _reconnect_worker(self, host, port, item, saved, label, old_viewer):
        """4.9: even on an unexpected error the window must not stay at 'reconnecting…' forever."""
        try:
            self._reconnect_worker_inner(host, port, item, saved, label, old_viewer)
        except Exception as ex:
            log_error(f"reconnect: {ex!r}")
            self.call(self._reconnect_giveup, old_viewer, None)

    def _reconnect_worker_inner(self, host, port, item, saved, label, old_viewer):
        MAX_TRIES = 15
        tries = 0
        last_key = None
        while tries < MAX_TRIES:
            if old_viewer.closed:         # the user closed the old window
                return
            tries += 1
            bridge = Bridge(self)
            sess = ClientSession(host, port, bridge, use_tls=bool(self.settings["use_tls"]))
            try:
                sess.open(lambda hello: saved, self.settings.display_name)
            except Cancelled:
                last_key = "password"     # a password is needed and none is saved — automatic isn't possible
                break
            except Exception as ex:
                last_key = error_key(ex)
                self.call(old_viewer.retry_status, tries, MAX_TRIES, last_key)   # 5.7: reason on screen
                if isinstance(ex, ConnectError) and ex.code in ("bad_pw", "old_client", "locked", "rejected",
                                                                "no_pw", "tls_required", "blocked"):
                    break
                time.sleep(min(5, 1 + tries))
                continue
            self.call(self._reconnect_ok, old_viewer, item, sess, bridge, label)
            return
        self.call(self._reconnect_giveup, old_viewer, last_key)

    def _reconnect_ok(self, old_viewer, item, sess, bridge, label):
        geo, full, zoomed = None, False, False
        try:                                       # 5.2: open the new window at the old one's position and size
            geo = old_viewer.win.geometry()
            full = bool(old_viewer.win.attributes("-fullscreen"))
            zoomed = old_viewer.win.state() == "zoomed"
        except Exception:
            pass
        try:
            old_viewer.closed = True
            old_viewer.win.destroy()
        except Exception:
            pass
        if old_viewer in self.viewers:
            self.viewers.remove(old_viewer)
        if item and self.store.get(item["id"]):
            item = self.store.touch(item["id"], None, None) or item
            if sess.info.get("phone") and item.get("os") != "android":
                item = self.store.update(item["id"], os="android") or item
        self.set_status(tr("Yenidən qoşuldu: ", "Reconnected: ") + label, T.GREEN)
        nv = Viewer(self, sess, bridge, item, reconnect=True)
        self.viewers.append(nv)
        try:
            if full:
                nv.win.attributes("-fullscreen", True)
            elif zoomed:
                nv.win.state("zoomed")
            elif geo:
                nv.win.geometry(geo)
        except Exception:
            pass
        self.refresh_cards()

    def _reconnect_giveup(self, old_viewer, key=None):
        old_viewer.reconnect_failed_ui(key)

    # ------------------------------------------------------------------ phone
    def ensure_phone_tools(self, then):
        scrcpy, adb = phone.find_tools(self.settings["scrcpy_dir"])
        if scrcpy:
            then(scrcpy, adb)
            return
        if not messagebox.askyesno(
                APP_NAME, tr("Telefon üçün scrcpy proqramı lazımdır (pulsuz, ~10 MB, github.com).\n"
                             "İndi avtomatik endirilsin?",
                             "The phone needs the scrcpy program (free, ~10 MB, github.com).\n"
                             "Download it automatically now?"), parent=self.root):
            return
        self.set_status(tr("scrcpy endirilir…", "downloading scrcpy…"), T.TEXT)

        def work():
            try:
                s, a = phone.download_scrcpy(
                    lambda got, total: self.call(self.set_status,
                                                 tr("scrcpy endirilir… ", "downloading scrcpy… ") + f"{got * 100 // max(total, 1)}%", T.TEXT))
                if not s:
                    raise RuntimeError(tr("endirildi, amma scrcpy.exe tapılmadı", "downloaded, but scrcpy.exe wasn't found"))
                self.call(self.set_status, tr("scrcpy hazırdır.", "scrcpy is ready."), T.GREEN)
                self.call(then, s, a)
            except Exception as ex:
                self.call(self.set_status, tr("scrcpy endirilmədi", "scrcpy wasn't downloaded"), T.ACCENT)
                self.call(messagebox.showerror, APP_NAME,
                          tr(f"scrcpy endirilmədi:\n{ex}\n\nƏl ilə: github.com/Genymobile/scrcpy/releases "
                             f"səhifəsindən win64 zip-i endir və {phone.SCRCPY_HOME} qovluğuna aç.",
                             f"scrcpy wasn't downloaded:\n{ex}\n\nManually: download the win64 zip from "
                             f"github.com/Genymobile/scrcpy/releases and extract it to {phone.SCRCPY_HOME}."))

        threading.Thread(target=work, daemon=True).start()

    def phone_pair(self, ip, pair_port, code, cb):
        def go(scrcpy, adb):
            def work():
                try:
                    ok, out = phone.adb_pair(adb, ip, pair_port, code)
                except Exception as ex:
                    ok, out = False, str(ex)
                self.call(cb, ok, out)
            threading.Thread(target=work, daemon=True).start()
        self.ensure_phone_tools(go)

    def connect_phone(self, it):
        def go(scrcpy, adb):
            self.set_status(f"{it['name']} — " + tr("telefona qoşulur…", "connecting to the phone…"), T.TEXT)

            def work():
                try:
                    ok, out, serial = phone.adb_connect(adb, it["host"], it["port"])
                    if not ok:
                        self.call(self._phone_failed, it["name"], out)
                        return
                    proc = phone.launch_scrcpy(scrcpy, adb, serial, it["name"], audio=it.get("audio", False))
                    self.store.touch(it["id"])
                    self.call(self.refresh_cards)
                    self.call(self.set_status, f"{it['name']} " + tr("açıldı.", "opened."), T.GREEN)
                    lines = []
                    for line in proc.stdout:
                        lines.append(line.rstrip())
                        del lines[:-15]
                    rc = proc.wait()
                    if rc not in (0, None):
                        self.call(self._phone_failed, it["name"], "\n".join(lines[-8:]))
                except Exception as ex:
                    self.call(self._phone_failed, it["name"], str(ex))

            threading.Thread(target=work, daemon=True).start()

        self.ensure_phone_tools(go)

    def _phone_failed(self, name, out):
        self.set_status(f"{name}: " + tr("telefona qoşulmaq alınmadı", "couldn't connect to the phone"), T.ACCENT)
        messagebox.showerror(APP_NAME, f"{name}\n\n" + tr(
                             "Telefona qoşulmaq alınmadı.\n\n"
                             "Yoxla:\n• Telefonda Tailscale qoşulub və Wi-Fi-dadır?\n"
                             "• Wireless debugging açıqdır? (Telefon yenidən başlayanda port dəyişir —\n"
                             "  kartda sağ klik → Telefon ayarları ilə yeni portu yaz.)\n"
                             "• İlk dəfədirsə, əvvəl cütləşdir (pair).\n\n"
                             "Ətraflı: ",
                             "Couldn't connect to the phone.\n\n"
                             "Check:\n• Is Tailscale connected on the phone and is it on Wi-Fi?\n"
                             "• Is Wireless debugging on? (The port changes when the phone restarts —\n"
                             "  right-click the card → Phone settings and enter the new port.)\n"
                             "• If it's the first time, pair first.\n\n"
                             "Details: ") + out[-600:], parent=self.root)

    # ------------------------------------------------------------------ window / exit
    def show_window(self):
        self.root.deiconify()
        self.root.state("normal")
        self.root.lift()
        self.root.attributes("-topmost", True)
        self.root.after(200, lambda: self.root.attributes("-topmost", False))
        self.root.focus_force()

    def on_close(self):
        if self.tray.ok and self.settings["tray_on_close"]:
            self.root.withdraw()
            if not self.settings["tray_hint_shown"]:
                self.settings.set(tray_hint_shown=True)
                Toast(self.root, APP_NAME, tr("Proqram saatın yanında işləməyə davam edir. "
                                              "Tam bağlamaq üçün ikona sağ klik → Çıxış.",
                                              "The program keeps running next to the clock. "
                                              "To quit completely right-click the icon → Exit."))
        else:
            self.quit()

    def quit(self):
        if self.quitting:
            return
        self.quitting = True
        for v in list(self.viewers):
            try:
                v.close()
            except Exception:
                pass
        self.stop_host()
        self.tray.stop()
        self.ping_wake.set()
        try:
            self.root.destroy()
        finally:
            os._exit(0)


def run():
    start_hidden = "--tray" in sys.argv
    sock = claim_instance()
    if sock is None:
        return                 # already open — we told it to "show"
    app = App(sock, start_hidden=start_hidden)
    app.root.mainloop()
