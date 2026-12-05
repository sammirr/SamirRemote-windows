"""Remote screen window, file transfer rows and the remote file browser."""
import os
import threading
import time
import tkinter as tk
from tkinter import filedialog, ttk

from PIL import Image, ImageTk

from . import fx
from . import ui_theme as T
from . import tsnet, winutil
from .client_core import ClientHandlers, error_key, reason_text
from .audio_out import AudioPlayer
from .common import APP_NAME, DEFAULT_PRESET, fmt_size, get_lang, internet_ok, tr as _t
from .frames import FrameComposer, decode_patches

try:
    from tkinterdnd2 import DND_FILES
except Exception:
    DND_FILES = None

KEYMAP = {
    "Return": "enter", "KP_Enter": "enter", "BackSpace": "backspace", "Tab": "tab",
    "Escape": "esc", "space": "space", "Delete": "delete", "Insert": "insert",
    "Home": "home", "End": "end", "Prior": "page_up", "Next": "page_down",
    "Left": "left", "Right": "right", "Up": "up", "Down": "down",
    "Shift_L": "shift", "Shift_R": "shift_r", "Control_L": "ctrl_l", "Control_R": "ctrl_r",
    "Alt_L": "alt_l", "Alt_R": "alt_r", "Caps_Lock": "caps_lock", "Num_Lock": "num_lock",
    "Win_L": "cmd", "Win_R": "cmd_r", "Super_L": "cmd", "Super_R": "cmd_r",
    "App": "menu", "Menu": "menu", "Print": "print_screen", "Pause": "pause",
    **{f"F{i}": f"f{i}" for i in range(1, 13)},
}
MOUSE_BTN = {1: "left", 2: "middle", 3: "right"}
STATE_SHIFT, STATE_CTRL = 0x1, 0x4
_EN = {
    '(Sürükləmək üçün: pip install tkinterdnd2)': '(For drag & drop: pip install tkinterdnd2)',
    'Avtomatik (tövsiyə olunur)': 'Automatic (recommended)',
    'Aşağı (zəif internet)': 'Low (weak internet)',
    'Bağlantı donmuşdu (cavab gəlmirdi) — avtomatik yenidən qoşulur…': 'Connection froze (no reply) — reconnecting automatically…',
    'Bağlantı qırıldı — avtomatik yenidən qoşulur…': 'Connection lost — reconnecting automatically…',
    'Bağlantı yoxdur.': 'Not connected.',
    'Bağlantını kəs': 'Disconnect',
    'Başlanğıc': 'Start',
    'Bütün ekranlar': 'All screens',
    'Disk və ya qovluğun özünü yox, içindəkiləri seç.': 'Select the contents, not the drive or folder itself.',
    'Dəyişmə tarixi': 'Modified',
    'Endirmə başladı — gedişatı əsas pəncərənin altında görə bilərsən.': 'Download started — see progress at the bottom of the main window.',
    'Fayl göndər…': 'Send files…',
    'Fayllar': 'Files',
    'Göndəriləcək fayllar': 'Files to send',
    'Göndəriləcək qovluq': 'Folder to send',
    'Görüntü ilişmişdi — axın yenidən başladılır…': 'The picture got stuck — restarting the stream…',
    'Görünüş': 'View',
    'Harada saxlanılsın?': 'Where to save?',
    'Keyfiyyət': 'Quality',
    'Ləğv et': 'Cancel',
    'Maksimum': 'Maximum',
    'Monitor': 'Monitor',
    'Orijinal ölçü (1:1)': 'Original size (1:1)',
    'Orta': 'Medium',
    'Qarşı kompüterdən fayl al…': 'Get files from the other computer…',
    'Qovluq göndər…': 'Send folder…',
    'Qovluğu aç': 'Open folder',
    'Tapşırıq meneceri': 'Task Manager',
    'Telefon': 'Phone',
    'Telefondan fayl al…': 'Get files from phone…',
    'Telefonun səsini burada eşit': "Hear the phone's sound here",
    'Video (H.264) bu cihazda işləmədi — JPEG rejiminə keçirəm…': "Video (H.264) didn't work on this device — switching to JPEG…",
    'Yenilə': 'Refresh',
    'Yüklənir…': 'Loading…',
    'Yüksək': 'High',
    'birbaşa ✓': 'direct ✓',
    'Ölçü': 'Size',
    'Əvvəl fayl və ya qovluq seç.': 'Select a file or folder first.',
    '⏻ Söndür menyusu': '⏻ Power menu',
    '▢ Son tətbiqlər': '▢ Recents',
    '◀ Geri': '◀ Back',
    '⚙ Sürətli ayarlar': '⚙ Quick settings',
    '⚠ qarşıda admin pəncərə — idarə olunmur (orada Administrator rejimi lazımdır)': "⚠ admin window on the other side — can't control (enable Administrator mode there)",
    '⬆ Yuxarı': '⬆ Up',
    '⬇ Seçilənləri endir': '⬇ Download selected',
    '⬤ Ana ekran': '⬤ Home',
    '💡 Ekranı yandır': '💡 Wake screen',
    '📸 Ekran şəkli': '📸 Screenshot',
    '🔇 Səs: bağlı': '🔇 Sound: off',
    '🔇 Səssiz': '🔇 Mute',
    '🔈 Səs: açıq': '🔈 Sound: on',
    '🔉 Səs −': '🔉 Volume −',
    '🔊 Səs +': '🔊 Volume +',
    '🔒 Ekranı kilidlə': '🔒 Lock screen',
    '🔒 Kilidlə': '🔒 Lock',
    '🔔 Bildirişlər': '🔔 Notifications',
}


def L(az):
    """5.4: text for the current language (English from the _EN table)."""
    return _EN.get(az, az) if get_lang() == "en" else az


PHONE_BAR = (("◀ Geri", "back"), ("⬤ Ana ekran", "home"), ("▢ Son tətbiqlər", "recents"),
             ("🔔", "notifications"), ("⚙ Wi-Fi", "quick_settings"), ("🔉", "vol_down"), ("🔊", "vol_up"),
             ("🔒 Kilidlə", "lock"))
PHONE_KEYS = (("◀ Geri", "back"), ("⬤ Ana ekran", "home"), ("▢ Son tətbiqlər", "recents"),
              ("🔔 Bildirişlər", "notifications"), ("⚙ Sürətli ayarlar", "quick_settings"),
              ("🔊 Səs +", "vol_up"), ("🔉 Səs −", "vol_down"), ("🔇 Səssiz", "mute"),
              ("🔒 Ekranı kilidlə", "lock"), ("💡 Ekranı yandır", "wake"), ("📸 Ekran şəkli", "screenshot"), ("⏻ Söndür menyusu", "power"))
QUALITY_LABELS = (("auto", "Avtomatik (tövsiyə olunur)"), ("low", "Aşağı (zəif internet)"),
                  ("medium", "Orta"), ("high", "Yüksək"), ("max", "Maksimum"))


class Bridge(ClientHandlers):
    """Between the network thread and the Viewer. Keeps frames that arrive before the Viewer exists."""

    def __init__(self, app):
        self.app = app
        self.viewer = None
        self.composer = FrameComposer()
        self.lock = threading.Lock()

    def frame(self, fw, fh, patches):
        """On the network thread: decodes the patches and pastes them onto the full image (even if there's no viewer yet)."""
        try:
            decoded = decode_patches(patches)
        except Exception:
            return
        with self.lock:
            self.composer.apply(fw, fh, decoded)
            if self.viewer:
                self.viewer.on_patches(fw, fh, decoded)

    def stats(self, data):
        if self.viewer:
            self.app.call(self.viewer.on_stats, data)

    def resized(self, info):
        if self.viewer:
            self.app.call(self.viewer.on_resized, dict(info))

    def clipboard(self, text):
        self.app.call(self.app.on_remote_clipboard, text, self.viewer)

    def listing(self, data):
        if self.viewer:
            self.app.call(self.viewer.on_listing, data)

    def video(self, w, h, rgb):
        """Network thread: full RGB frame (H.264). Put it into composer.full and notify the viewer."""
        try:
            img = Image.frombytes("RGB", (w, h), rgb)
        except Exception:
            return
        with self.lock:
            self.composer.full = img
            if self.viewer:
                self.viewer.on_video(w, h)

    def audio(self, pkt):
        v = self.viewer
        if v and v.player:
            v.player.feed(pkt)

    def closed(self):
        if self.viewer:
            self.app.call(self.viewer.on_closed)


class TransferRow:
    def __init__(self, viewer, tr, title):
        self.viewer = viewer
        self.tr = tr
        self.title = title
        f = self.frame = tk.Frame(viewer.tbar, bg=T.PANEL)
        f.pack(fill="x", padx=8, pady=3)
        self.lbl = tk.Label(f, text=title, bg=T.PANEL, fg=T.TEXT, font=(T.FONT, 9), anchor="w",
                            width=60)
        self.lbl.pack(side="left")
        self.bar = ttk.Progressbar(f, style="Dark.Horizontal.TProgressbar", length=220,
                                   mode="determinate", maximum=100)
        self.bar.pack(side="left", padx=8)
        self.btn = T.button(f, L("Ləğv et"), self.cancel, "dark", font=(T.FONT, 8, "bold"),
                            padx=8, pady=2)
        self.btn.pack(side="left")
        viewer.tbar.pack(fill="x", side="bottom", before=viewer.canvas)

    def cancel(self):
        self.viewer.sess.cancel(self.tr)
        self.lbl.config(text=f"{self.title} — " + _t("ləğv edilir…", "cancelling…"))

    def update(self):
        tr = self.tr
        files = f"{tr.count} fayl, " if tr.count > 1 else ""
        cur = f" — {tr.current}" if tr.current and tr.count > 1 else ""
        self.lbl.config(text=f"{self.title}: {files}{fmt_size(tr.done)} / {fmt_size(tr.total)}"
                             f" ({tr.percent:.0f}%){cur}"[:110])
        self.bar["value"] = tr.percent

    def done(self):
        tr = self.tr
        self.btn.destroy()
        if tr.cancelled:
            text, color = f"{self.title}: " + _t("ləğv edildi", "cancelled"), T.MUTED
        elif tr.errors:
            text, color = f"{self.title}: {tr.ok_count} " + _t("fayl alındı, xəta: ", "files received, error: ") + f"{tr.errors[0]}", T.ACCENT
        else:
            where = _t("qarşı kompüterdə: ", "on the other computer: ") + (tr.folder or "") if tr.kind == "up" else ""
            text, color = f"{self.title}: ✔ {tr.ok_count} " + _t("fayl hazırdır", "files ready") + f"  {where}", T.GREEN
        self.lbl.config(text=text[:140], fg=color)
        self.bar["value"] = 100 if not tr.errors and not tr.cancelled else self.bar["value"]
        if tr.kind == "down" and tr.ok_count and tr.folder:
            T.button(self.frame, L("Qovluğu aç"), lambda: winutil.open_folder(tr.folder), "dark",
                     font=(T.FONT, 8, "bold"), padx=8, pady=2).pack(side="left")
        self.frame.after(8000 if not tr.errors else 20000, self.remove)

    def remove(self):
        try:
            self.frame.destroy()
            if not self.viewer.tbar.winfo_children():
                self.viewer.tbar.pack_forget()
        except tk.TclError:
            pass


class Viewer:
    def __init__(self, app, sess, bridge, item, reconnect=False):
        self.app = app
        self.sess = sess
        self.item = item
        self.label = item["name"]
        self.alive = True
        self.closed = False
        self.bridge = bridge
        self.lock = bridge.lock
        self.pending = []          # patches to draw on screen in 1:1 mode
        self.scaled = None         # ready image in scaled mode
        self.need_full = True
        self.dirty = False
        self.frame_size = None
        self.photo_size = None
        self.server_stats = {}
        self.conn = None
        self.rx_last = (time.time(), 0)
        self.disp = (0, 0, 1, 1)
        self.cw, self.ch = 1280, 720
        self.last_move = 0.0
        self._pressed = set()
        self.frames = 0
        self.fps_t = time.time()
        self.browser = None
        self.view_job = None
        self.sent_view = None
        info = sess.info
        self.remote_size = (info["w"], info["h"])
        self.is_phone = bool(info.get("phone"))
        self.player = None
        self.sound_on = tk.BooleanVar(value=True)
        self.phone_mute = tk.BooleanVar(value=bool(app.settings["phone_mute"]))   # 6.0

        w = self.win = tk.Toplevel(app.root, bg="black")
        sw, sh = w.winfo_screenwidth(), w.winfo_screenheight()
        rw, rh = self.remote_size
        scale = min(sw * 0.85 / rw, sh * 0.80 / rh, 1.0)
        gw, gh = int(rw * scale), int(rh * scale) + 30
        if info.get("phone"):
            gw, gh = max(gw, 420), gh + 70          # room for the bottom button bar
            w.minsize(320, 300)
        w.geometry(f"{gw}x{gh}")
        w.title(f"{self.label} — {APP_NAME}")
        self._build_menu(info)

        if self.is_phone:
            self._build_phone_bar()
        self.tbar = tk.Frame(w, bg=T.PANEL)        # file transfer rows (shown when needed)
        self.canvas = tk.Canvas(w, bg="black", highlightthickness=0)
        self.canvas.pack(fill="both", expand=True)
        self.img_id = self.canvas.create_image(0, 0, anchor="nw")
        self.msg_id = None
        self.photo = None

        c = self.canvas
        c.bind("<Configure>", self.on_resize)
        c.bind("<Motion>", self.on_motion)
        for n in (1, 2, 3):
            c.bind(f"<ButtonPress-{n}>", lambda e, n=n: self.on_button(e, n, "down"))
            c.bind(f"<ButtonRelease-{n}>", lambda e, n=n: self.on_button(e, n, "up"))
            c.bind(f"<B{n}-Motion>", self.on_motion)
        c.bind("<MouseWheel>", self.on_wheel)
        w.bind("<KeyPress>", lambda e: self.on_key(e, "kd"))
        w.bind("<KeyRelease>", lambda e: self.on_key(e, "ku"))
        w.bind("<FocusOut>", lambda e: self.app.sync_clipboard_now())
        w.protocol("WM_DELETE_WINDOW", self.close)

        if DND_FILES and hasattr(w, "drop_target_register"):
            try:
                w.drop_target_register(DND_FILES)
                w.dnd_bind("<<Drop>>", self.on_drop)
            except Exception:
                pass

        with self.lock:
            bridge.viewer = self
            if bridge.composer.full is not None:
                self.frame_size = bridge.composer.full.size
                self.dirty = True
        threading.Thread(target=self._conn_loop, daemon=True).start()
        if self.is_phone:
            self.set_sound()
        w.focus_force()
        c.focus_set()
        w.after(15, self.refresh)
        # 5.2/5.4: beam from this computer (left) to the remote (right); 1.5 s green transition on first connect
        self.beam = fx.Beam(c, self._beam_box(), bg="#000000", left="pc",
                            right="phone" if self.is_phone else "pc")
        fx.play(fx.CONNECTED)
        if reconnect:
            w.after(80, lambda: self._beam_safe(fx.A_CONNECTED, self._beam_clear))
        else:
            self.beam.backdrop = (0, 0, self.cw, self.ch)
            w.after(30, lambda: self._beam_safe(fx.A_LINK, self._beam_clear))

    # ------------------------------------------------------------ menyu
    def _build_menu(self, info):
        m = tk.Menu(self.win)
        q = tk.Menu(m, tearoff=0)
        self.preset = tk.StringVar(value=DEFAULT_PRESET)
        for key, text in QUALITY_LABELS:
            text = L(text)
            q.add_radiobutton(label=text, value=key, variable=self.preset,
                              command=lambda: self.sess.event({"t": "cfg", "preset": self.preset.get()}))
        m.add_cascade(label=L("Keyfiyyət"), menu=q)

        mons = info.get("monitors") or []
        self.mon_var = tk.IntVar(value=info.get("monitor", 1))
        if len(mons) > 2:
            mm = tk.Menu(m, tearoff=0)
            for i, mon in enumerate(mons):
                text = L("Bütün ekranlar") if i == 0 else f"Monitor {i}  ({mon['w']}×{mon['h']})"
                mm.add_radiobutton(label=text, value=i, variable=self.mon_var,
                                   command=lambda: self.sess.event({"t": "cfg", "monitor": self.mon_var.get()}))
            m.add_cascade(label=L("Monitor"), menu=mm)

        f = tk.Menu(m, tearoff=0)
        f.add_command(label=L("Fayl göndər…"), command=self.send_files)
        f.add_command(label=L("Qovluq göndər…"), command=self.send_folder)
        f.add_separator()
        f.add_command(label=L("Telefondan fayl al…") if info.get("phone") else L("Qarşı kompüterdən fayl al…"),
                      command=self.open_browser)
        if not DND_FILES:
            f.add_separator()
            f.add_command(label=L("(Sürükləmək üçün: pip install tkinterdnd2)"), state="disabled")
        m.add_cascade(label=L("Fayllar"), menu=f)

        v = tk.Menu(m, tearoff=0)
        v.add_command(label=L("Orijinal ölçü (1:1)"), command=self.size_1to1)
        v.add_command(label=_t("Tam ekran / geri   (Ctrl+Shift+F12)", "Full screen / back   (Ctrl+Shift+F12)"), command=self.toggle_full)
        m.add_cascade(label=L("Görünüş"), menu=v)
        if info.get("phone"):
            ph = tk.Menu(m, tearoff=0)
            for text, act in PHONE_KEYS:
                text = L(text)
                ph.add_command(label=text, command=lambda a=act: self.phone(a))
            ph.add_separator()
            ph.add_checkbutton(label=L("Telefonun səsini burada eşit"), variable=self.sound_on, command=self.set_sound)
            ph.add_checkbutton(label=_t("Telefonda səssiz et (səs yalnız kompüterdə)",
                                        "Mute the phone (sound only on this computer)"),
                               variable=self.phone_mute, command=self.set_sound)
            m.add_cascade(label=L("Telefon"), menu=ph)
        else:
            m.add_command(label=L("Tapşırıq meneceri"), command=self.send_task_manager)
        m.add_command(label=L("Bağlantını kəs"), command=self.close)
        self.win.config(menu=m)

    # ------------------------------------------------------------ phone
    def _build_phone_bar(self):
        """Bottom bar: buttons are split evenly in a grid — all visible even in a narrow window."""
        bar = tk.Frame(self.win, bg=T.PANEL)
        bar.pack(side="bottom", fill="x")
        items = [(L(text), (lambda a=act: self.phone(a))) for text, act in PHONE_BAR]
        btns = []
        for text, cmd in items:
            btns.append(T.button(bar, text, cmd, "dark", font=(T.FONT, 9, "bold"), padx=4, pady=3))
        self.sound_btn = T.button(bar, L("🔈 Səs: açıq"), self.toggle_sound, "dark", font=(T.FONT, 9, "bold"),
                                  padx=4, pady=3)
        btns.append(self.sound_btn)
        self.batt_lbl = tk.Label(bar, text="", bg=T.PANEL, fg=T.MUTED, font=(T.FONT, 9))
        self._phone_bar = bar
        self._phone_btns = btns
        self._phone_cols = 0
        bar.bind("<Configure>", self._layout_phone_bar)
        self._layout_phone_bar()

    def _layout_phone_bar(self, _e=None):
        """Pick the column count by window width (wide: 1 row, narrow: 2-3 rows)."""
        bar, btns = self._phone_bar, self._phone_btns
        width = max(bar.winfo_width(), self.win.winfo_width(), 200)
        cols = max(3, min(len(btns), width // 95))
        if cols == self._phone_cols:
            return
        self._phone_cols = cols
        for c in range(len(btns) + 1):
            bar.grid_columnconfigure(c, weight=0, uniform="")
        for c in range(cols):
            bar.grid_columnconfigure(c, weight=1, uniform="pb")
        for i, b in enumerate(btns):
            b.grid(row=i // cols, column=i % cols, sticky="ew", padx=2, pady=2)
        rows = (len(btns) + cols - 1) // cols
        self.batt_lbl.grid(row=rows, column=0, columnspan=cols, sticky="e", padx=6)

    def phone(self, action):
        self.sess.event({"t": "phone", "a": action})
        self.canvas.focus_set()

    def toggle_sound(self):
        self.sound_on.set(not self.sound_on.get())
        self.set_sound()

    def set_sound(self):
        on = self.sound_on.get()
        if on and not self.player:
            self.player = AudioPlayer()
        elif not on and self.player:
            self.player.close()
            self.player = None
        mute = bool(self.phone_mute.get())
        if mute != bool(self.app.settings["phone_mute"]):
            self.app.settings.set(phone_mute=mute)
        # 6.0: mute the phone itself when its sound comes to the computer (so TikTok etc. don't play in two places)
        self.sess.event({"t": "audio", "on": on, "mute": mute})
        if hasattr(self, "sound_btn"):
            self.sound_btn.config(text=L("🔈 Səs: açıq") if on else L("🔇 Səs: bağlı"))

    def send_task_manager(self):
        """Ctrl+Shift+Esc (Windows doesn't accept Ctrl+Alt+Del from programs)."""
        for spec, down in (("ctrl_l", True), ("shift", True), ("esc", True),
                           ("esc", False), ("shift", False), ("ctrl_l", False)):
            self.sess.event({"t": "kd" if down else "ku", "special": spec})

    # ------------------------------------------------------------ from the network
    def _fit(self, fw, fh):
        cw, ch = self.cw, self.ch
        k = min(cw / fw, ch / fh)
        dw, dh = max(1, int(fw * k)), max(1, int(fh * k))
        if abs(dw - fw) <= 2 and abs(dh - fh) <= 2:      # nearly the same size → show 1:1
            dw, dh = fw, fh
        return dw, dh, (cw - dw) // 2, (ch - dh) // 2

    def on_patches(self, fw, fh, decoded):
        """On the network thread (under bridge.lock)."""
        dw, dh, ox, oy = self._fit(fw, fh)
        if (dw, dh) == (fw, fh):
            if self.frame_size != (fw, fh) or self.scaled is not None:
                self.need_full = True
            self.scaled = None
            self.pending.extend(decoded)
            if len(self.pending) > 32:
                self.pending.clear()
                self.need_full = True
        else:
            # the window size differs (e.g. while resizing) — scale here, don't load the main thread
            img = self.bridge.composer.full.resize((dw, dh), Image.BILINEAR)
            self.scaled = (img, ox, oy, dw, dh)
            self.pending.clear()
        self.frame_size = (fw, fh)
        self.dirty = True

    def on_video(self, fw, fh):
        """On the network thread (under bridge.lock): a full frame arrived, redraw."""
        self.scaled = None
        self.pending.clear()
        self.need_full = True
        self.frame_size = (fw, fh)
        self.dirty = True

    def on_stats(self, data):
        self.server_stats = data or {}
        if self.is_phone and hasattr(self, "batt_lbl"):
            b = self.server_stats.get("battery")
            if isinstance(b, int) and b >= 0:
                self.batt_lbl.config(text=f"{'⚡' if self.server_stats.get('charging') else '🔋'} {b}%")
            if self.player and self.player.error:
                self.batt_lbl.config(text=_t("Səs xətası: ", "Sound error: ") + f"{self.player.error[:60]}")

    def _conn_loop(self):
        """Is Tailscale connected directly or via a relay (slow)? Check every 15 seconds."""
        warned = False
        while self.alive and not self.closed:
            r = tsnet.peer_connection(self.sess.host)
            if r:
                kind, where = r
                self.conn = L("birbaşa ✓") if kind == "direct" else f"RELAY {where} " + _t("(yavaş)", "(slow)")
                if kind == "relay" and not warned:
                    warned = True
                    self.app.call(self.app.relay_warning, self.label, where)
            for _ in range(15):
                if not self.alive:
                    return
                time.sleep(1)

    def on_resized(self, info):
        self.remote_size = (info["w"], info["h"])
        self.mon_var.set(info.get("monitor", self.mon_var.get()))

    def on_listing(self, data):
        if self.browser and self.browser.alive:
            self.browser.on_listing(data)

    # ------------------------------------------------------------ 5.2/5.4: beam effect, backdrop and message
    def _canvas_size(self):
        try:
            w, h = self.canvas.winfo_width(), self.canvas.winfo_height()   # 5.8: the real visible size
            return (w if w > 1 else self.cw), (h if h > 1 else self.ch)
        except tk.TclError:
            return self.cw, self.ch

    def _beam_box(self):
        cw, ch = self._canvas_size()
        bw, bh = min(420, max(200, cw - 40)), 120
        return (cw / 2 - bw / 2, ch / 2 - bh - 10, bw, bh)

    def _beam_safe(self, mode, done=None, backdrop=None):
        """backdrop: None — based on the mode itself (LINK green, LOST/RETRY full red backdrop)."""
        if self.closed:
            return
        try:
            self.beam.set_box(self._beam_box())
            full = mode in (fx.A_LINK, fx.A_LOST, fx.A_RETRY) if backdrop is None else backdrop
            if full:
                cw, ch = self._canvas_size()
                self.beam.backdrop = (0, 0, cw, ch)
            else:
                self.beam.backdrop = None
            self.beam.play(mode, done)
        except tk.TclError:
            pass

    def _beam_clear(self):
        try:
            self.beam.backdrop = None
            self.beam.stop()
        except tk.TclError:
            pass

    def _beam_lost(self, retry):
        self._beam_safe(fx.A_LOST, (lambda: self._beam_safe(fx.A_RETRY)) if retry else None)

    def _msg(self, text, size=15, button=None, detail=""):
        """5.4: readable message on top of the red backdrop; button=(text, function) — a button below it."""
        c = self.canvas
        self._last_msg = (text, size, button, detail)
        note = getattr(self, "_fault_note", "")
        try:
            c.delete("beammsg")
            cw, ch = self._canvas_size()
            y = ch / 2 + 30
            self.msg_id = c.create_text(cw / 2, y, fill="#ffffff", font=(T.FONT, size, "bold"), text=text,
                                        justify="center", width=max(200, cw - 80), anchor="n",
                                        tags="beammsg")
            if detail:                                   # 5.7: reasons (as bullets)
                db = c.bbox(self.msg_id) or (0, y, 0, y + 30)
                self.msg_id = c.create_text(cw / 2, db[3] + 10, fill="#f3dede", font=(T.FONT, 10),
                                            text=detail, justify="left", width=max(200, min(cw - 60, 520)),
                                            anchor="n", tags="beammsg")
            if note:                                     # 5.5: whose side the problem is on — extra line
                nb = c.bbox(self.msg_id) or (0, y, 0, y + 30)
                self.msg_id = c.create_text(cw / 2, nb[3] + 10, fill="#ffd27a", font=(T.FONT, 12, "bold"),
                                            text=note, justify="center", width=max(200, cw - 80), anchor="n",
                                            tags="beammsg")
            if button:
                bb = c.bbox(self.msg_id) or (0, y, 0, y + 40)
                label, fn = button
                by = bb[3] + 22
                tid = c.create_text(cw / 2, by, text=label, fill=fx.WHITE, font=(T.FONT, 12, "bold"),
                                    tags=("beammsg", "beambtn"))
                tb = c.bbox(tid)
                rid = c.create_rectangle(tb[0] - 18, tb[1] - 9, tb[2] + 18, tb[3] + 9, fill="#b71c1c",
                                         outline="#ff6b6b", width=1, tags=("beammsg", "beambtn"))
                c.tag_raise(tid)
                c.tag_bind("beambtn", "<Button-1>", lambda _e: fn())
                c.tag_bind("beambtn", "<Enter>", lambda _e: c.itemconfig(rid, fill="#d32f2f"))
                c.tag_bind("beambtn", "<Leave>", lambda _e: c.itemconfig(rid, fill="#b71c1c"))
            c.tag_raise("beammsg")
        except tk.TclError:
            pass

    def _manual_reconnect(self):
        """5.4: the "Reconnect" button on the red screen."""
        if self.closed:
            return
        if self.app.begin_auto_reconnect(self):
            self._beam_safe(fx.A_RETRY)
            self._msg(_t("Yenidən qoşulur…", "Reconnecting…"))
            self.win.title(f"{self.label} — " + _t("yenidən qoşulur…", "reconnecting…") + f" — {APP_NAME}")

    # ------------------------------------------------------------ 5.5: whose side is the problem on?
    def _diagnose(self, kicked=False):
        """Check in the background: does this computer have internet? If yes the problem is on the remote (red),
        if not it's on this computer. If it was ended on purpose — the remote."""
        self._diag_id = getattr(self, "_diag_id", 0) + 1
        my_id = self._diag_id

        def work():
            if kicked:
                fault = "right"
            elif getattr(self, "_close_key", None) == "unreachable":
                fault = "left"                          # no Tailscale/network on this computer
            else:
                fault = "right" if internet_ok() else "left"
            self.app.call(lambda: self._apply_fault(fault, kicked, my_id))

        threading.Thread(target=work, daemon=True, name="diagnose").start()

    def _apply_fault(self, fault, kicked, my_id):
        if self.closed or my_id != getattr(self, "_diag_id", 0):
            return
        try:
            self.beam.set_fault(fault)
        except tk.TclError:
            return
        self._fault_note = self._fault_text(fault, kicked)
        if getattr(self, "_last_msg", None):
            self._msg(*self._last_msg)

    def _fault_text(self, fault, kicked):
        if kicked:
            return ""
        if fault == "left":
            return _t("⚠ Problem bu kompüterdədir: internet bağlantısı yoxdur.",
                      "⚠ The problem is on this computer: no internet connection.")
        if self.is_phone:
            return _t("⚠ Problem telefondadır: ekran kilidlənib və ya ekran paylaşımı dayandı, internet kəsilib, "
                      "SamirBeam bağlanıb.",
                      "⚠ The problem is on the phone: the screen was locked or screen sharing stopped, the internet "
                      "dropped, or SamirBeam was closed.")
        return _t("⚠ Problem kompüterdədir: kompüter sönülü və ya yuxudadır, SamirBeam bağlanıb və ya internet "
                  "kəsilib.",
                  "⚠ The problem is on the computer: it's off or asleep, SamirBeam was closed, or the internet "
                  "dropped.")

    def _disconnected_ui(self, text, detail=""):
        self.win.title(f"{self.label} — " + _t("BAĞLANTI KƏSİLDİ", "DISCONNECTED") + f" — {APP_NAME}")
        self._beam_lost(retry=False)
        self._msg(text, 15, (_t("Yenidən qoşul", "Reconnect"), self._manual_reconnect), detail)

    # ------------------------------------------------------------ 5.7: reasons (separate for phone/computer)
    def _reason(self, key):
        title, body = reason_text(key, self.is_phone, _t)
        return title, body

    def _retry_text(self, n, total, key):
        """5.8: header only — the reason goes in the ⚠ line below (no repetition)."""
        head = _t("Bağlantı qırıldı — avtomatik yenidən qoşulur…", "Connection lost — reconnecting automatically…")
        if n:
            head += f" ({n}/{total})"
        return head, ""

    def retry_status(self, n, total, key):
        """Called by the App's reconnect worker after every failed attempt."""
        if self.closed:
            return
        self._close_key = key or getattr(self, "_close_key", "closed")
        head, body = self._retry_text(n, total, self._close_key)
        self._msg(head, 14, None, body)
        self._diagnose()

    def on_closed(self):
        self.alive = False
        if self.closed:
            return
        self._fault_note = ""
        kicked = getattr(self.sess, "kicked", None)
        if kicked:                                   # 5.2: ended on purpose — no auto-reconnect
            self._diagnose(kicked=True)
            fx.play(fx.LOST)
            who = _t("telefonda", "on the phone") if self.is_phone else _t("qarşı kompüterdə",
                                                                           "on the other computer")
            self._disconnected_ui(_t("Qarşı tərəf bağlantını kəsdi.", "The other side ended the connection."),
                                  _t(f"• {who.capitalize()} «Bağlantını kəs» basıldı və ya paylaşım dayandırıldı.",
                                     f"• «Disconnect» was pressed or sharing was stopped {who}."))
            return
        reason = getattr(self.sess, "stall_reason", None)
        end = getattr(self.sess, "end_error", None)
        self._close_key = "dead" if reason == "dead" else (error_key(end) if end is not None else "closed")
        # The network dropped (the user didn't close it) — try to reconnect automatically.
        self._diagnose()
        if self.app.begin_auto_reconnect(self):
            fx.play(fx.LOST)
            self._beam_lost(retry=True)
            self.win.title(f"{self.label} — " + _t("yenidən qoşulur…", "reconnecting…") + f" — {APP_NAME}")
            if getattr(self.sess, "fallback_jpeg", False):
                self._msg(L("Video (H.264) bu cihazda işləmədi — JPEG rejiminə keçirəm…"))
            elif reason == "stalled":
                self._msg(L("Görüntü ilişmişdi — axın yenidən başladılır…"))
            else:
                head, body = self._retry_text(0, 15, self._close_key)
                self._msg(head, 14, None, body)
            return
        fx.play(fx.LOST)
        self._disconnected_ui(_t("Bağlantı kəsildi.", "Disconnected."))

    def reconnect_failed_ui(self, key=None):
        """Called by the App when automatic reconnect failed."""
        if self.closed:
            return
        key = key or getattr(self, "_close_key", "closed")
        if key in ("password", "busy", "rejected", "old", "blocked", "tls_required", "locked"):
            title, body = self._reason(key)               # these aren't network issues — state the reason plainly
            self._diagnose(kicked=True)
            self._disconnected_ui(title, body)
            return
        self._diagnose()
        self._disconnected_ui(_t("Avtomatik yenidən qoşulma alınmadı.", "Automatic reconnect failed."))

    # ------------------------------------------------------------ screen
    def _show_full(self, img, ox, oy, dw, dh):
        if self.photo is not None and self.photo_size == img.size:
            self.photo.paste(img)
        else:
            self.photo = ImageTk.PhotoImage(img)
            self.photo_size = img.size
            self.canvas.itemconfig(self.img_id, image=self.photo)
        self.canvas.coords(self.img_id, ox, oy)
        self.disp = (ox, oy, dw, dh)

    def refresh(self):
        if self.closed:
            return
        scaled = full_copy = None
        pend = []
        with self.lock:
            dirty, self.dirty = self.dirty, False
            if dirty:
                scaled, self.scaled = self.scaled, None
                pend, self.pending = self.pending, []
                full = self.bridge.composer.full
                if scaled is None and full is not None and (
                        self.need_full or self.photo is None or self.photo_size != full.size):
                    full_copy = full.copy()
                    pend = []
                self.need_full = False
        if scaled is not None:
            self._show_full(*scaled)
            self.frames += 1
        elif full_copy is not None:
            fw, fh = full_copy.size
            _dw, _dh, ox, oy = self._fit(fw, fh)
            self._show_full(full_copy, ox, oy, fw, fh)
            self.frames += 1
        elif pend:
            # Copy only the changed patches onto the existing image (with Tk's own C code — very fast)
            name = str(self.photo)
            for x, y, im in pend:
                small = ImageTk.PhotoImage(im)
                self.win.tk.call(name, "copy", str(small), "-to", x, y)
            self.frames += 1
        now = time.time()
        if now - self.fps_t >= 1 and self.alive:
            self._update_title(now)
        self.win.after(10, self.refresh)

    def _update_title(self, now):
        dt = now - self.fps_t
        fps = self.frames / dt
        t0, b0 = self.rx_last
        kb = (self.sess.rx_bytes - b0) / max(0.001, now - t0) / 1024
        self.rx_last = (now, self.sess.rx_bytes)
        st = self.server_stats
        parts = [f"{fps:.0f} kadr/san", f"{kb:.0f} KB/s"]
        if st.get("overlay_hidden"):                # 6.1: the phone's panel is hidden from sharing and the screenshot fails
            parts.insert(0, _t("⚠ Telefonun yuxarı paneli görünmür — telefonda Əlçatımlılıq → SamirBeam-ı söndürüb "
                               "yenidən aç (Android 11+ lazımdır)",
                               "⚠ The phone's top panel isn't visible — on the phone turn Accessibility → SamirBeam "
                               "off and on again (needs Android 11+)"))
        if (st.get("cap_err") or 0) >= 3 and not self.is_phone:   # 6.2: the host can't capture its screen — but the connection is alive
            parts.insert(0, _t("⚠ Qarşı kompüterin ekranı tutulmur (kilid ekranı, UAC pəncərəsi və ya monitor sönüb) — "
                               "bağlantı yaşayır, ekran açılan kimi görüntü qayıdacaq",
                               "⚠ The other computer's screen can't be captured (lock screen, UAC prompt or monitor off) — "
                               "the connection is alive, the picture returns once the screen is back"))
        if st.get("fg_admin"):
            parts.insert(0, L("⚠ qarşıda admin pəncərə — idarə olunmur (orada Administrator rejimi lazımdır)"))
        quiet = self.sess.since_rx() if hasattr(self.sess, "since_rx") else 0
        if quiet >= 3:
            parts.insert(0, f"⚠ {quiet:.0f} " + _t("san cavab yoxdur — yoxlanılır…", "s no reply — checking…"))
        elif kb >= 20 and fps < 1 and not self.is_phone:      # 6.2: a large frame is in transit — slow internet, but working
            parts.insert(0, _t("⏳ zəif internet — görüntü yüklənir…", "⏳ slow internet — picture loading…"))
        if st.get("rtt") is not None:
            parts.append(_t("gecikmə", "latency") + f" {st['rtt']} ms")
        if st.get("lvl"):
            parts.append(_t("keyfiyyət", "quality") + f" {st['lvl']}/{st.get('lvls', 5)}")
        if self.conn:
            parts.append(self.conn)
        self.win.title(f"{self.label} — " + " · ".join(parts) + f" — {APP_NAME}")
        self.frames, self.fps_t = 0, now

    def on_resize(self, e):
        with self.lock:
            self.cw, self.ch = max(1, e.width), max(1, e.height)
            self.need_full = True
            self.dirty = True
        if self.view_job:
            self.win.after_cancel(self.view_job)
        self.view_job = self.win.after(250, self.send_view)
        b = getattr(self, "beam", None)                 # 5.4: the red/green backdrop grows with the window
        if b is not None and b.backdrop:
            b.backdrop = (0, 0, max(1, e.width), max(1, e.height))
            b.set_box(self._beam_box())
            if b.job is None and b.mode != fx.IDLE:
                try:
                    b._draw(5.0)
                except tk.TclError:
                    pass
            if getattr(self, "_last_msg", None):
                self._msg(*self._last_msg)

    def send_view(self):
        """Tell the server the window size — so it doesn't send extra pixels."""
        self.view_job = None
        view = [self.cw, self.ch]
        if view != self.sent_view and self.cw > 50 and self.ch > 50:
            self.sent_view = view
            self.sess.event({"t": "cfg", "view": view})

    def size_1to1(self):
        self.win.attributes("-fullscreen", False)
        self.win.state("normal")
        rw, rh = self.remote_size
        extra = self.tbar.winfo_height() if self.tbar.winfo_ismapped() else 0
        self.win.geometry(f"{rw}x{rh + extra}")

    def toggle_full(self):
        self.win.attributes("-fullscreen", not self.win.attributes("-fullscreen"))

    def norm(self, e):
        ox, oy, dw, dh = self.disp
        return (e.x - ox) / dw, (e.y - oy) / dh

    # ------------------------------------------------------------ mouse / keyboard
    def on_motion(self, e):
        now = time.time()
        if now - self.last_move < 0.025:
            return
        self.last_move = now
        x, y = self.norm(e)
        x, y = min(max(x, 0.0), 1.0), min(max(y, 0.0), 1.0)
        self.sess.event({"t": "move", "x": x, "y": y})

    def on_button(self, e, n, t):
        self.canvas.focus_set()
        x, y = self.norm(e)
        _ox, _oy, dw, dh = self.disp
        tx, ty = 14 / max(dw, 1), 14 / max(dh, 1)       # 14 px margin from the image edge (edge swipes)
        inside = -tx <= x <= 1.0 + tx and -ty <= y <= 1.0 + ty
        if t == "down":
            if not inside:                       # click on the black border — don't touch the screen edge
                return
            self._pressed.add(n)
        else:
            if n not in self._pressed:           # release of a key that wasn't pressed — don't send
                return
            self._pressed.discard(n)
        x, y = min(max(x, 0.0), 1.0), min(max(y, 0.0), 1.0)
        self.sess.event({"t": t, "b": MOUSE_BTN[n], "x": x, "y": y})

    def on_wheel(self, e):
        dy = int(e.delta / 120) or (1 if e.delta > 0 else -1)
        self.sess.event({"t": "scroll", "dy": dy})
        return "break"

    def on_key(self, e, t):
        ctrl, shift = e.state & STATE_CTRL, e.state & STATE_SHIFT
        if e.keysym == "F12" and ctrl and shift:
            if t == "kd":
                self.toggle_full()
            return "break"
        if t == "kd" and ctrl and e.keysym.lower() == "v":
            self.app.sync_clipboard_now()          # send the clipboard before pasting
        if e.keysym in KEYMAP:
            self.sess.event({"t": t, "special": KEYMAP[e.keysym]})
        elif e.char and len(e.char) == 1 and e.char.isprintable():
            self.sess.event({"t": t, "ch": e.char})
        elif len(e.keysym) == 1:
            self.sess.event({"t": t, "ch": e.keysym.lower()})
        return "break"

    # ------------------------------------------------------------ fayllar
    def on_drop(self, event):
        paths = [p for p in self.win.tk.splitlist(event.data) if os.path.exists(p)]
        if paths:
            self.upload(paths)
        return getattr(event, "action", "copy")

    def send_files(self):
        paths = filedialog.askopenfilenames(parent=self.win, title=L("Göndəriləcək fayllar"))
        if paths:
            self.upload(list(paths))

    def send_folder(self):
        d = filedialog.askdirectory(parent=self.win, title=L("Göndəriləcək qovluq"))
        if d:
            self.upload([d])

    def upload(self, paths):
        if not self.alive:
            return
        names = os.path.basename(paths[0].rstrip("\\/")) + (_t(" və ", " and ") + f"{len(paths) - 1}" + _t(" başqa", " more")
                                                            if len(paths) > 1 else "")
        row = {}
        tr = self.sess.upload(paths,
                              on_progress=lambda t: self.app.call(lambda: row["r"].update()),
                              on_done=lambda t: self.app.call(lambda: row["r"].done()))
        row["r"] = TransferRow(self, tr, _t("⬆ Göndərilir: ", "⬆ Sending: ") + names)

    def download(self, paths, dest):
        name = os.path.basename(paths[0].rstrip("\\/")) or paths[0]
        names = name + (_t(" və ", " and ") + f"{len(paths) - 1}" + _t(" başqa", " more") if len(paths) > 1 else "")
        row = {}
        tr = self.sess.download(paths, dest,
                                on_progress=lambda t: self.app.call(lambda: row["r"].update()),
                                on_done=lambda t: self.app.call(lambda: row["r"].done()))
        row["r"] = TransferRow(self, tr, _t("⬇ Endirilir: ", "⬇ Downloading: ") + names)

    def open_browser(self):
        if self.browser and self.browser.alive:
            self.browser.w.lift()
            return
        self.browser = RemoteBrowser(self)

    def close(self):
        self.alive = False
        self.closed = True
        if self.player:
            self.player.close()
            self.player = None
        self.sess.close()
        if self.browser and self.browser.alive:
            self.browser.close()
        try:
            self.win.destroy()
        except tk.TclError:
            pass
        self.app.viewer_closed(self)


class RemoteBrowser:
    def __init__(self, viewer):
        self.v = viewer
        self.alive = True
        self.req = None
        self.path = ""
        self.parent = None
        self.entries = {}
        w = self.w = tk.Toplevel(viewer.win, bg=T.PANEL)
        w.title(f"{viewer.label} — fayllar")
        w.geometry("720x480")
        w.protocol("WM_DELETE_WINDOW", self.close)

        top = tk.Frame(w, bg=T.PANEL)
        top.pack(fill="x", padx=8, pady=8)
        T.button(top, L("⬆ Yuxarı"), self.up, "dark", font=(T.FONT, 9, "bold"), padx=8, pady=3).pack(side="left")
        T.button(top, "🏠", lambda: self.go(""), "dark", font=(T.FONT, 9), padx=8, pady=3).pack(side="left", padx=4)
        self.addr = T.entry(top, 60, font_size=10)
        self.addr.pack(side="left", fill="x", expand=True, ipady=3, padx=4)
        self.addr.bind("<Return>", lambda e: self.go(self.addr.get().strip()))
        T.button(top, L("Yenilə"), lambda: self.go(self.path), "dark", font=(T.FONT, 9, "bold"),
                 padx=8, pady=3).pack(side="left")

        mid = tk.Frame(w, bg=T.PANEL)
        mid.pack(fill="both", expand=True, padx=8)
        self.tree = ttk.Treeview(mid, columns=("size", "date"), selectmode="extended")
        self.tree.heading("#0", text="Ad", anchor="w")
        self.tree.heading("size", text=L("Ölçü"), anchor="e")
        self.tree.heading("date", text=L("Dəyişmə tarixi"), anchor="w")
        self.tree.column("#0", width=380)
        self.tree.column("size", width=90, anchor="e")
        self.tree.column("date", width=140)
        sb = ttk.Scrollbar(mid, orient="vertical", command=self.tree.yview)
        self.tree.configure(yscrollcommand=sb.set)
        sb.pack(side="right", fill="y")
        self.tree.pack(side="left", fill="both", expand=True)
        self.tree.bind("<Double-1>", self.on_double)
        self.tree.bind("<Return>", self.on_double)

        bottom = tk.Frame(w, bg=T.PANEL)
        bottom.pack(fill="x", padx=8, pady=8)
        self.status = T.label(bottom, L("Yüklənir…"), 9, color=T.MUTED)
        self.status.pack(side="left")
        T.button(bottom, L("⬇ Seçilənləri endir"), self.download).pack(side="right")
        self.go("")

    def go(self, path):
        if not self.v.alive:
            self.status.config(text=L("Bağlantı yoxdur."), fg=T.ACCENT)
            return
        self.status.config(text=L("Yüklənir…"), fg=T.MUTED)
        self.req = self.v.sess.request_list(path)

    def up(self):
        if self.path:
            self.go(self.parent or "")

    def on_listing(self, d):
        if d.get("req") != self.req:
            return
        if d.get("err"):
            self.status.config(text=_t("Açmaq olmadı: ", "Couldn't open: ") + f"{d['err']}", fg=T.ACCENT)
            return
        self.path = d.get("path") or ""
        self.parent = d.get("parent")
        self.addr.delete(0, "end")
        self.addr.insert(0, self.path)
        self.tree.delete(*self.tree.get_children())
        self.entries.clear()
        for e in d.get("entries", []):
            icon = "📁  " if e["d"] else "📄  "
            size = "" if e["d"] else fmt_size(e["s"])
            date = time.strftime("%d.%m.%Y %H:%M", time.localtime(e["m"])) if e.get("m") else ""
            iid = self.tree.insert("", "end", text=icon + e["n"], values=(size, date))
            self.entries[iid] = e
        n = len(d.get("entries", []))
        self.status.config(text=f"{n} " + _t("element", "items") if self.path else L("Başlanğıc"), fg=T.MUTED)

    def on_double(self, _e=None):
        sel = self.tree.selection()
        if len(sel) == 1 and self.entries.get(sel[0], {}).get("d"):
            self.go(self.entries[sel[0]]["p"])
        elif sel:
            self.download()

    def download(self):
        sel = [self.entries[i] for i in self.tree.selection() if i in self.entries]
        if not sel:
            self.status.config(text=L("Əvvəl fayl və ya qovluq seç."), fg=T.ORANGE)
            return
        if not self.path:
            self.status.config(text=L("Disk və ya qovluğun özünü yox, içindəkiləri seç."), fg=T.ORANGE)
            return
        dest = filedialog.askdirectory(parent=self.w, title=L("Harada saxlanılsın?"),
                                       initialdir=winutil.known_folder("downloads"))
        if not dest:
            return
        self.v.download([e["p"] for e in sel], os.path.normpath(dest))
        self.status.config(text=L("Endirmə başladı — gedişatı əsas pəncərənin altında görə bilərsən."),
                           fg=T.GREEN)

    def close(self):
        self.alive = False
        try:
            self.w.destroy()
        except tk.TclError:
            pass
