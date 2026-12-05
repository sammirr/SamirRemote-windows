"""Dialog windows."""
import os
import tkinter as tk
from tkinter import filedialog, messagebox

from . import ui_theme as T
from .common import APP_NAME, MODES, mode_text, parse_address, tr


# ---------------------------------------------------------------- ask for text
def ask_text(parent, title, prompt, initial="", show=None):
    w = T.dialog(parent, title)
    res = {"v": None}
    T.label(w, prompt, padx=20, pady=12).pack(anchor="w")
    e = T.entry(w, width=32, show=show)
    e.pack(padx=20, ipady=4)
    e.insert(0, initial)
    e.select_range(0, "end")

    def ok(_=None):
        res["v"] = e.get()
        w.destroy()

    row = tk.Frame(w, bg=T.PANEL)
    row.pack(fill="x", padx=20, pady=14)
    T.button(row, tr("Yadda saxla", "Save"), ok).pack(side="right")
    T.button(row, tr("Ləğv et", "Cancel"), w.destroy, "dark").pack(side="right", padx=8)
    e.bind("<Return>", ok)
    w.bind("<Escape>", lambda _e: w.destroy())
    T.center(w, parent)
    e.focus_force()
    w.grab_set()
    parent.wait_window(w)
    return res["v"]


# ---------------------------------------------------------------- connection password
class PasswordDialog:
    def __init__(self, parent, target, can_remember, error=None):
        self.result = None
        w = self.w = T.dialog(parent, APP_NAME)
        T.label(w, f"{target} — " + tr("qoşulma", "connect"), 12, True, padx=20, pady=(14)).pack(anchor="w")
        if error:
            T.label(w, error, color=T.ACCENT, padx=20).pack(anchor="w")
        T.label(w, tr("Qarşı kompüterin şifrəsi:", "Password of the other computer:"), 9, color=T.MUTED, padx=20).pack(anchor="w", pady=(6, 0))
        self.e = T.entry(w, width=30, show="•", font_size=12)
        self.e.pack(padx=20, pady=(2, 8), ipady=5)
        self.remember = tk.BooleanVar(value=False)
        if can_remember:
            T.checkbox(w, tr("Şifrəni yadda saxla", "Remember password"), self.remember).pack(anchor="w", padx=16)
        row = tk.Frame(w, bg=T.PANEL)
        row.pack(fill="x", padx=20, pady=14)
        T.button(row, tr("Qoşul", "Connect"), self.ok).pack(side="right")
        T.button(row, tr("Ləğv et", "Cancel"), w.destroy, "dark").pack(side="right", padx=8)
        self.e.bind("<Return>", lambda _e: self.ok())
        w.bind("<Escape>", lambda _e: w.destroy())
        T.center(w, parent)
        self.e.focus_force()
        w.grab_set()
        parent.wait_window(w)

    def ok(self):
        if self.e.get():
            self.result = (self.e.get(), self.remember.get())
            self.w.destroy()


# ---------------------------------------------------------------- set password
def set_password_dialog(parent):
    w = T.dialog(parent, tr("Şifrə təyin et", "Set password"))
    res = {"v": None}
    T.label(w, tr("Bu kompüterə qoşulmaq üçün şifrə", "Password for connecting to this computer"), 12, True, padx=20, pady=12).pack(anchor="w")
    T.label(w, tr("Ən az 8 simvol. Bu şifrəni yalnız özün bil.", "At least 8 characters. Keep this password to yourself."), 9, color=T.MUTED,
            padx=20).pack(anchor="w")
    T.label(w, tr("Yeni şifrə:", "New password:"), 9, color=T.MUTED, padx=20).pack(anchor="w", pady=(10, 0))
    e1 = T.entry(w, 30, show="•")
    e1.pack(padx=20, ipady=4)
    T.label(w, tr("Təkrar:", "Repeat:"), 9, color=T.MUTED, padx=20).pack(anchor="w", pady=(8, 0))
    e2 = T.entry(w, 30, show="•")
    e2.pack(padx=20, ipady=4)
    err = T.label(w, "", 9, color=T.ACCENT, padx=20)
    err.pack(anchor="w", pady=(6, 0))

    def ok(_=None):
        a, b = e1.get(), e2.get()
        if len(a) < 8:
            err.config(text=tr("Şifrə ən az 8 simvol olmalıdır.", "The password must be at least 8 characters."))
        elif a != b:
            err.config(text=tr("Şifrələr eyni deyil.", "The passwords don't match."))
        else:
            res["v"] = a
            w.destroy()

    row = tk.Frame(w, bg=T.PANEL)
    row.pack(fill="x", padx=20, pady=14)
    T.button(row, tr("Yadda saxla", "Save"), ok).pack(side="right")
    T.button(row, tr("Ləğv et", "Cancel"), w.destroy, "dark").pack(side="right", padx=8)
    e2.bind("<Return>", ok)
    e1.bind("<Return>", lambda _e: e2.focus_set())
    w.bind("<Escape>", lambda _e: w.destroy())
    T.center(w, parent)
    e1.focus_force()
    w.grab_set()
    parent.wait_window(w)
    return res["v"]


# ---------------------------------------------------------------- "Allow / Deny"
class ApprovalDialog:
    TIMEOUT = 30

    def __init__(self, root, name, ip, on_result):
        self.on_result = on_result
        self.left = self.TIMEOUT
        self.done = False
        w = self.w = tk.Toplevel(root, bg=T.PANEL)
        w.title(f"{APP_NAME} — " + tr("qoşulma istəyi", "connection request"))
        w.resizable(False, False)
        w.attributes("-topmost", True)
        w.protocol("WM_DELETE_WINDOW", lambda: self.finish(False))
        T.label(w, tr("🔔  Qoşulma istəyi", "🔔  Connection request"), 13, True, padx=24, pady=(16)).pack(anchor="w")
        T.label(w, f"{name}  ({ip})", 11, padx=24).pack(anchor="w")
        T.label(w, tr("bu kompüteri uzaqdan idarə etmək istəyir.", "wants to control this computer remotely."), 10, color=T.MUTED,
                padx=24).pack(anchor="w", pady=(2, 0))
        self.timer = T.label(w, "", 9, color=T.MUTED, padx=24)
        self.timer.pack(anchor="w", pady=(8, 0))
        row = tk.Frame(w, bg=T.PANEL)
        row.pack(fill="x", padx=24, pady=16)
        T.button(row, tr("İcazə ver", "Allow"), lambda: self.finish(True), "green").pack(side="right")
        T.button(row, tr("Rədd et", "Deny"), lambda: self.finish(False)).pack(side="right", padx=8)
        T.center(w)
        w.lift()
        w.focus_force()
        try:
            w.bell()
        except tk.TclError:
            pass
        self.tick()

    def tick(self):
        if self.done:
            return
        if self.left <= 0:
            self.finish(False)
            return
        self.timer.config(text=tr(f"{self.left} saniyə ərzində cavab verilməsə, rədd ediləcək.",
                                     f"Will be denied if not answered within {self.left} seconds."))
        self.left -= 1
        self.w.after(1000, self.tick)

    def finish(self, ok):
        if self.done:
            return
        self.done = True
        try:
            self.w.destroy()
        except tk.TclError:
            pass
        self.on_result(ok)


# ---------------------------------------------------------------- active session banner
class ActiveBanner:
    """Red strip that is always visible while someone controls this computer."""

    def __init__(self, root, name, on_kick, animate=True):
        w = self.w = tk.Toplevel(root, bg=T.ACCENT)
        w.overrideredirect(True)
        w.attributes("-topmost", True)
        try:
            w.attributes("-alpha", 0.95)
        except tk.TclError:
            pass
        f = tk.Frame(w, bg=T.ACCENT)
        f.pack(padx=2, pady=2)
        tk.Label(f, text=f"●  {name} " + tr("bu kompüteri uzaqdan idarə edir", "is controlling this computer"), bg=T.ACCENT, fg=T.ACCENT_DARK,
                 font=(T.FONT, 10, "bold"), padx=12, pady=6).pack(side="left")
        kick = tk.Label(f, text=tr("Bağlantını kəs", "Disconnect"), bg="#b71c1c", fg="white", cursor="hand2",
                        font=(T.FONT, 9, "bold"), padx=10, pady=4)
        kick.pack(side="left", padx=(4, 6))
        kick.bind("<Button-1>", lambda e: on_kick())
        w.update_idletasks()
        x = (w.winfo_screenwidth() - w.winfo_width()) // 2
        from . import fx
        if animate and fx.anim_on():                 # 5.2: slides in from the top
            h = w.winfo_height()
            w.geometry(f"+{x}+{-h}")
            self._slide(x, -h, h)
        else:
            w.geometry(f"+{x}+0")
        self._keep_on_top()

    def _slide(self, x, y, h, step=0):
        try:
            k = min(1.0, (step + 1) / 14)
            e = 1 - (1 - k) ** 3
            self.w.geometry(f"+{x}+{int(-h + h * e)}")
            if k < 1.0:
                self.w.after(16, lambda: self._slide(x, y, h, step + 1))
        except tk.TclError:
            pass

    def _keep_on_top(self):
        try:
            self.w.lift()
            self.w.attributes("-topmost", True)
            self.w.after(3000, self._keep_on_top)
        except tk.TclError:
            pass

    def close(self):
        try:
            self.w.destroy()
        except tk.TclError:
            pass


# ---------------------------------------------------------------- small notification
class Toast:
    active = []

    def __init__(self, root, title, text, action_text=None, action=None, seconds=7):
        w = self.w = tk.Toplevel(root, bg=T.BORDER)
        w.overrideredirect(True)
        w.attributes("-topmost", True)
        f = tk.Frame(w, bg=T.PANEL)
        f.pack(padx=1, pady=1)
        tk.Label(f, text=title, bg=T.PANEL, fg=T.TEXT, font=(T.FONT, 10, "bold"),
                 anchor="w", padx=14, pady=(8)).pack(fill="x")
        tk.Label(f, text=text, bg=T.PANEL, fg=T.MUTED, font=(T.FONT, 9), anchor="w",
                 justify="left", wraplength=320, padx=14).pack(fill="x")
        row = tk.Frame(f, bg=T.PANEL)
        row.pack(fill="x", padx=14, pady=10)
        if action:
            T.button(row, action_text, lambda: (action(), self.close()), font=(T.FONT, 9, "bold"),
                     padx=10, pady=4).pack(side="left")
        T.button(row, tr("Bağla", "Close"), self.close, "dark", font=(T.FONT, 9), padx=10, pady=4).pack(side="right")
        w.update_idletasks()
        Toast.active.append(self)
        self._place()
        w.after(seconds * 1000, self.close)

    def _place(self):
        y = self.w.winfo_screenheight() - 60
        for t in reversed(Toast.active):
            try:
                t.w.update_idletasks()
                h = t.w.winfo_height()
                y -= h + 10
                t.w.geometry(f"+{t.w.winfo_screenwidth() - t.w.winfo_width() - 20}+{y}")
            except tk.TclError:
                pass

    def close(self):
        if self in Toast.active:
            Toast.active.remove(self)
        try:
            self.w.destroy()
        except tk.TclError:
            pass


# ---------------------------------------------------------------- ayarlar
class SettingsDialog:
    def __init__(self, app):
        self.app = app
        s = app.settings
        w = self.w = T.dialog(app.root, f"{APP_NAME} — Ayarlar")
        pad = {"padx": 20}

        T.label(w, tr("Ayarlar", "Settings"), 14, True, padx=20, pady=12).pack(anchor="w")

        T.label(w, tr("Bu kompüterin adı (qarşı tərəfdə görünür):", "This computer's name (shown on the other side):"), 9, color=T.MUTED, **pad).pack(anchor="w")
        self.name = T.entry(w, 34)
        self.name.insert(0, s["name"])
        self.name.pack(anchor="w", ipady=3, **pad)

        T.label(w, tr("Uzaqdan giriş qaydası:", "Remote access mode:"), 9, color=T.MUTED, **pad).pack(anchor="w", pady=(12, 0))
        self.mode = tk.StringVar(value=s["mode"])
        for key in MODES:
            T.radio(w, mode_text(key), self.mode, key).pack(anchor="w", padx=16)

        pw_row = tk.Frame(w, bg=T.PANEL)
        pw_row.pack(fill="x", pady=(8, 0), **pad)
        self.pw_state = T.label(pw_row, "", 9)
        self.pw_state.pack(side="left")
        T.button(pw_row, tr("Şifrəni dəyiş", "Change password"), self.change_pw, "dark", font=(T.FONT, 9, "bold"),
                 padx=10, pady=3).pack(side="right")
        self._refresh_pw()

        T.label(w, "Port:", 9, color=T.MUTED, **pad).pack(anchor="w", pady=(12, 0))
        self.port = T.entry(w, 8)
        self.port.insert(0, str(s["port"]))
        self.port.pack(anchor="w", ipady=3, **pad)

        T.label(w, tr("Gələn fayllar qovluğu:", "Incoming files folder:"), 9, color=T.MUTED, **pad).pack(anchor="w", pady=(12, 0))
        inbox_row = tk.Frame(w, bg=T.PANEL)
        inbox_row.pack(fill="x", **pad)
        self.inbox = T.entry(inbox_row, 34, font_size=9)
        self.inbox.insert(0, s.inbox)
        self.inbox.pack(side="left", ipady=3)
        T.button(inbox_row, tr("Seç…", "Choose…"), self.pick_inbox, "dark", font=(T.FONT, 9), padx=8,
                 pady=3).pack(side="left", padx=6)

        self.autostart = tk.BooleanVar(value=app.autostart_enabled())
        self.tray = tk.BooleanVar(value=s["tray_on_close"])
        self.clip = tk.BooleanVar(value=s["clipboard"])
        box = tk.Frame(w, bg=T.PANEL)
        box.pack(fill="x", pady=(12, 0), padx=16)
        T.checkbox(box, tr("Windows açılanda avtomatik başla (gizli, saatın yanında)", "Start automatically with Windows (hidden, next to the clock)"),
                   self.autostart).pack(anchor="w")
        T.checkbox(box, tr("Pəncərəni bağlayanda saatın yanına gizlət", "Hide next to the clock when the window is closed"), self.tray).pack(anchor="w")
        T.checkbox(box, tr("Ümumi buraxılış (Ctrl+C / Ctrl+V) kompüterlər arasında", "Shared clipboard (Ctrl+C / Ctrl+V) between computers"),
                   self.clip).pack(anchor="w")
        self.admin = tk.BooleanVar(value=app.admin_mode_enabled())
        T.checkbox(box, tr("Administrator rejimi (Task Manager və admin pəncərələri uzaqdan idarə olunsun)", "Administrator mode (control Task Manager and admin windows remotely)"),
                   self.admin).pack(anchor="w", pady=(6, 0))
        T.label(box, tr("   Windows açılanda da admin kimi başlayır. UAC bir dəfə soruşur.", "   Also starts as admin with Windows. UAC asks once."), 8,
                color=T.MUTED, bg=T.PANEL).pack(anchor="w")
        # 5.2: sound and animation
        self.fx_sounds = tk.BooleanVar(value=bool(s["fx_sounds"]))
        self.fx_anim = tk.BooleanVar(value=bool(s["fx_anim"]))
        T.checkbox(box, tr("Səslər — \"Kosmik qapı\" (açılış, qoşuldu, qopdu, kimsə bu kompüterə qoşuldu)", "Sounds — \"Space door\" (start, connected, lost, someone connected to this computer)"),
                   self.fx_sounds).pack(anchor="w", pady=(6, 0))
        T.checkbox(box, tr("Animasiyalar (şüa)", "Animations (beam)"), self.fx_anim).pack(anchor="w")
        vrow = tk.Frame(box, bg=T.PANEL)
        vrow.pack(anchor="w", fill="x", pady=(2, 0))
        T.label(vrow, tr("   Səs səviyyəsi", "   Volume"), 9, color=T.MUTED, bg=T.PANEL).pack(side="left")
        self.fx_vol = tk.Scale(vrow, from_=0, to=100, orient="horizontal", length=180, showvalue=True,
                               bg=T.PANEL, fg=T.TEXT, troughcolor=T.BG, highlightthickness=0, bd=0,
                               activebackground=T.ACCENT, sliderrelief="flat")
        self.fx_vol.set(int(s["fx_volume"]))
        self.fx_vol.pack(side="left", padx=8)
        self.fx_vol.bind("<ButtonRelease-1>", lambda _e: self._test_sound())

        row = tk.Frame(w, bg=T.PANEL)
        row.pack(fill="x", padx=20, pady=16)
        T.button(row, tr("Yadda saxla", "Save"), self.save).pack(side="right")
        T.button(row, tr("Ləğv et", "Cancel"), w.destroy, "dark").pack(side="right", padx=8)
        w.bind("<Escape>", lambda _e: w.destroy())
        T.center(w, app.root)
        w.grab_set()

    def _test_sound(self):
        if not self.fx_sounds.get():
            return
        from . import fx
        st = self.app.settings
        st.set(fx_volume=int(self.fx_vol.get()))     # test: play right away
        fx.play(fx.CONNECTED, force=True)

    def _refresh_pw(self):
        if self.app.settings.has_password:
            self.pw_state.config(text=tr("🔒 Şifrə təyin edilib", "🔒 Password is set"), fg=T.GREEN)
        else:
            self.pw_state.config(text=tr("⚠ Şifrə hələ təyin edilməyib", "⚠ No password set yet"), fg=T.ORANGE)

    def change_pw(self):
        pw = set_password_dialog(self.w)
        if pw:
            self.app.settings.set_password(pw)
            self._refresh_pw()

    def pick_inbox(self):
        d = filedialog.askdirectory(parent=self.w, initialdir=self.inbox.get() or None)
        if d:
            self.inbox.delete(0, "end")
            self.inbox.insert(0, os.path.normpath(d))

    def save(self):
        try:
            port = int(self.port.get())
            if not 0 < port < 65536:
                raise ValueError
        except ValueError:
            messagebox.showerror(APP_NAME, tr("Port 1–65535 arası rəqəm olmalıdır.", "The port must be a number between 1 and 65535."), parent=self.w)
            return
        mode = self.mode.get()
        if mode != "ask" and not self.app.settings.has_password:
            if not messagebox.askyesno(APP_NAME, tr("Bu rejim üçün şifrə lazımdır, amma hələ "
                                       "təyin edilməyib.\nİndi təyin etmək istəyirsən?",
                                       "This mode needs a password, but none is set yet.\nSet one now?"), parent=self.w):
                return
            self.change_pw()
            if not self.app.settings.has_password:
                return
        inbox = os.path.normpath(self.inbox.get().strip()) if self.inbox.get().strip() else ""
        if inbox == os.path.normpath(self.app.settings.default_inbox):
            inbox = ""
        self.app.apply_settings(
            name=self.name.get().strip(), mode=mode, port=port, inbox=inbox,
            tray_on_close=self.tray.get(), clipboard=self.clip.get(),
            autostart=self.autostart.get())
        self.app.settings.set(fx_sounds=bool(self.fx_sounds.get()), fx_anim=bool(self.fx_anim.get()),
                              fx_volume=int(self.fx_vol.get()))
        want_admin = self.admin.get()
        self.w.destroy()
        if want_admin != self.app.admin_mode_enabled():
            self.app.set_admin_mode(want_admin)


# ---------------------------------------------------------------- add / edit phone
class PhoneDialog:
    HELP = ("1) Telefona Tailscale qur və kompüterdəki eyni hesabla gir.\n"
            "2) Ayarlar → Telefon haqqında → \"Build number\"a 7 dəfə bas (Developer options açılır).\n"
            "3) Developer options → Wireless debugging-i aç.\n"
            "4) İlk dəfə: \"Pair device with pairing code\" bas, aşağıda IP, pair portu və 6 rəqəmli\n"
            "    kodu yazıb \"Cütləşdir\" bas.\n"
            "5) Qoşulma portu: Wireless debugging ekranında IP-nin yanında yazılan port.\n"
            "IP olaraq telefonun Tailscale IP-sini (100.x.x.x) yaz.")
    HELP_EN = ("1) Install Tailscale on the phone and sign in with the same account as the computer.\n"
               "2) Settings → About phone → tap \"Build number\" 7 times (Developer options appear).\n"
               "3) Developer options → turn on Wireless debugging.\n"
               "4) First time: tap \"Pair device with pairing code\", enter the IP, pair port and 6-digit\n"
               "    code below and press \"Pair\".\n"
               "5) Connect port: the port shown next to the IP on the Wireless debugging screen.\n"
               "For the IP enter the phone's Tailscale IP (100.x.x.x).")

    def __init__(self, app, item=None):
        self.app = app
        self.item = item
        w = self.w = T.dialog(app.root, tr("Android telefon", "Android phone"))
        T.label(w, tr("📱  Android telefon", "📱  Android phone") + (tr(" — dəyiş", " — edit") if item else tr(" əlavə et", " — add")), 13, True,
                padx=20, pady=12).pack(anchor="w")
        tk.Label(w, text=tr(self.HELP, self.HELP_EN), bg=T.CARD, fg=T.MUTED, font=(T.FONT, 9), justify="left",
                 padx=12, pady=10).pack(fill="x", padx=20)

        grid = tk.Frame(w, bg=T.PANEL)
        grid.pack(fill="x", padx=20, pady=(12, 0))
        T.label(grid, "Ad:", 9, color=T.MUTED).grid(row=0, column=0, sticky="w")
        self.name = T.entry(grid, 22)
        self.name.grid(row=0, column=1, sticky="w", pady=3, ipady=3)
        T.label(grid, tr("Telefonun IP-si:", "Phone IP:"), 9, color=T.MUTED).grid(row=1, column=0, sticky="w")
        self.ip = T.entry(grid, 22)
        self.ip.grid(row=1, column=1, sticky="w", pady=3, ipady=3)
        T.label(grid, tr("Qoşulma portu:", "Connect port:"), 9, color=T.MUTED).grid(row=2, column=0, sticky="w", padx=(0, 10))
        self.port = T.entry(grid, 8)
        self.port.grid(row=2, column=1, sticky="w", pady=3, ipady=3)
        self.audio = tk.BooleanVar(value=bool(item and item.get("audio")))
        T.checkbox(grid, tr("Telefonun səsi də gəlsin (daha çox internet)", "Also bring the phone's sound (uses more data)"), self.audio).grid(
            row=3, column=0, columnspan=2, sticky="w", pady=(4, 0))
        if item:
            self.name.insert(0, item["name"])
            self.ip.insert(0, item["host"])
            self.port.insert(0, str(item["port"]))

        pair = tk.Frame(w, bg=T.CARD)
        pair.pack(fill="x", padx=20, pady=(12, 0))
        T.label(pair, tr("Cütləşdirmə (yalnız ilk dəfə):", "Pairing (first time only):"), 9, True, bg=T.CARD).grid(
            row=0, column=0, columnspan=4, sticky="w", padx=10, pady=(8, 4))
        T.label(pair, tr("Pair portu:", "Pair port:"), 9, color=T.MUTED, bg=T.CARD).grid(row=1, column=0, padx=(10, 4))
        self.pair_port = T.entry(pair, 7)
        self.pair_port.grid(row=1, column=1, ipady=2)
        T.label(pair, tr("Kod:", "Code:"), 9, color=T.MUTED, bg=T.CARD).grid(row=1, column=2, padx=(10, 4))
        self.code = T.entry(pair, 8)
        self.code.grid(row=1, column=3, ipady=2)
        T.button(pair, tr("Cütləşdir", "Pair"), self.do_pair, "dark", font=(T.FONT, 9, "bold"),
                 padx=10, pady=3).grid(row=1, column=4, padx=10, pady=(0, 8))

        self.status = T.label(w, "", 9, color=T.MUTED, padx=20, wraplength=520, justify="left")
        self.status.pack(anchor="w", pady=(8, 0))

        row = tk.Frame(w, bg=T.PANEL)
        row.pack(fill="x", padx=20, pady=14)
        T.button(row, tr("Yadda saxla", "Save"), self.save).pack(side="right")
        T.button(row, tr("Ləğv et", "Cancel"), w.destroy, "dark").pack(side="right", padx=8)
        w.bind("<Escape>", lambda _e: w.destroy())
        T.center(w, app.root)
        self.name.focus_force()

    def _ip(self):
        ip = self.ip.get().strip()
        if not ip:
            raise ValueError("Telefonun IP-sini yaz.")
        return ip

    def do_pair(self):
        try:
            ip = self._ip()
            pport = int(self.pair_port.get())
            code = self.code.get().strip()
            if not code:
                raise ValueError(tr("6 rəqəmli kodu yaz.", "Enter the 6-digit code."))
        except ValueError as ex:
            self.status.config(text=str(ex) or tr("Pair portu rəqəm olmalıdır.", "The pair port must be a number."), fg=T.ACCENT)
            return
        self.status.config(text=tr("Cütləşdirilir…", "Pairing…"), fg=T.TEXT)
        self.app.phone_pair(ip, pport, code, self._pair_result)

    def _pair_result(self, ok, text):
        try:
            self.status.config(text=(tr("✔ Cütləşdirildi. İndi qoşulma portunu yazıb yadda saxla.", "✔ Paired. Now enter the connect port and save.")
                                     if ok else tr("Alınmadı: ", "Failed: ") + text),
                               fg=T.GREEN if ok else T.ACCENT)
        except tk.TclError:
            pass

    def save(self):
        try:
            ip = self._ip()
            port = int(self.port.get())
            if not 0 < port < 65536:
                raise ValueError
        except ValueError as ex:
            self.status.config(text=str(ex) if str(ex) else tr("Qoşulma portu rəqəm olmalıdır.", "The connect port must be a number."),
                               fg=T.ACCENT)
            return
        name = self.name.get().strip() or "Telefon"
        if self.item:
            self.app.store.update(self.item["id"], name=name, host=ip, port=port,
                                  audio=self.audio.get())
        else:
            self.app.store.add("phone", ip, port, name=name, audio=self.audio.get())
        self.app.refresh_cards()
        self.w.destroy()


def ask_address(parent, title, initial=""):
    v = ask_text(parent, title, tr("Ünvan (IP və ya IP:port):", "Address (IP or IP:port):"), initial)
    if v is None:
        return None
    try:
        return parse_address(v)
    except ValueError:
        messagebox.showerror(APP_NAME, tr("Ünvan düzgün deyil.", "The address is invalid."), parent=parent)
        return None
