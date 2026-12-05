"""Tray icon next to the clock (pystray). Without pystray the program runs without an icon."""
import threading

from PIL import Image, ImageDraw, ImageFont

from .common import tr


def make_icon_image(color=None, size=64, dot=None):
    """SamirBeam logo: dark square + green light beam + white "S" + glow."""
    from PIL import ImageFilter
    S = size
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    d.rounded_rectangle((2, 2, S - 3, S - 3), radius=S // 5, fill="#0F1711")

    cx, cy = int(S * 0.44), int(S * 0.52)
    # glow (blurred green ellipse)
    glow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    gr = int(S * 0.34)
    ImageDraw.Draw(glow).ellipse((cx - gr, cy - gr, cx + gr, cy + gr), fill=(43, 214, 122, 140))
    img.alpha_composite(glow.filter(ImageFilter.GaussianBlur(S * 0.09)))

    # light beam (two semi-transparent triangles)
    beam = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    bd = ImageDraw.Draw(beam)
    bd.polygon([(cx, cy), (int(S * 0.88), int(S * 0.26)), (int(S * 0.88), int(S * 0.78))], fill=(43, 214, 122, 170))
    bd.polygon([(cx, cy), (int(S * 0.74), int(S * 0.40)), (int(S * 0.74), int(S * 0.64))], fill=(150, 255, 205, 150))
    img.alpha_composite(beam)
    d = ImageDraw.Draw(img)

    # "S"
    try:
        font = ImageFont.truetype("segoeuib.ttf", int(S * 0.6))
    except Exception:
        try:
            font = ImageFont.truetype("arialbd.ttf", int(S * 0.6))
        except Exception:
            try:
                font = ImageFont.truetype("DejaVuSans-Bold.ttf", int(S * 0.6))
            except Exception:
                try:
                    font = ImageFont.load_default(size=int(S * 0.6))
                except TypeError:
                    font = ImageFont.load_default()
    box = d.textbbox((0, 0), "S", font=font)
    tw, th = box[2] - box[0], box[3] - box[1]
    d.text((int(S * 0.40) - tw / 2 - box[0], cy - th / 2 - box[1]), "S", fill="white", font=font)

    # light point (start of the beam)
    r = max(2, S // 22)
    d.ellipse((cx - r, cy - r, cx + r, cy + r), fill="white")

    if dot:
        r = size // 4
        d.ellipse((size - r - 2, size - r - 2, size - 2, size - 2), fill=dot, outline="white", width=2)
    return img


class Tray:
    def __init__(self, on_open, on_toggle_host, is_host_on, on_quit):
        self.ok = False
        self.icon = None
        try:
            import pystray
        except Exception:
            return
        self.pystray = pystray
        self.on_open, self.on_toggle_host, self.is_host_on, self.on_quit = \
            on_open, on_toggle_host, is_host_on, on_quit
        menu = pystray.Menu(
            pystray.MenuItem(tr("SamirBeam-u aç", "Open SamirBeam"), lambda i, it: self.on_open(), default=True),
            pystray.MenuItem(tr("Uzaqdan girişə icazə", "Allow remote access"), lambda i, it: self.on_toggle_host(),
                             checked=lambda it: self.is_host_on()),
            pystray.Menu.SEPARATOR,
            pystray.MenuItem(tr("Çıxış", "Exit"), lambda i, it: self.on_quit()),
        )
        self.icon = pystray.Icon("SamirRemote", make_icon_image(dot="#43a047"),
                                 "SamirBeam", menu)
        threading.Thread(target=self._run, daemon=True, name="tray").start()
        self.ok = True

    def _run(self):
        try:
            self.icon.run()
        except Exception:
            self.ok = False

    def set_state(self, state):
        """state: 'idle' (access on), 'off' (access off), 'active' (someone is controlling)."""
        if not self.icon:
            return
        dot = {"idle": "#43a047", "off": "#6b7280", "active": "#ffeb3b"}.get(state)
        title = {"idle": tr("SamirBeam — girişə açıqdır", "SamirBeam — open to access"),
                 "off": tr("SamirBeam — uzaqdan giriş bağlıdır", "SamirBeam — remote access is off"),
                 "active": tr("SamirBeam — UZAQDAN İDARƏ AKTİVDİR", "SamirBeam — REMOTE CONTROL ACTIVE")}.get(state, "SamirBeam")
        try:
            self.icon.icon = make_icon_image(dot=dot)
            self.icon.title = title
            self.icon.update_menu()
        except Exception:
            pass

    def notify(self, text, title="SamirBeam"):
        if self.icon:
            try:
                self.icon.notify(text, title)
            except Exception:
                pass

    def stop(self):
        if self.icon:
            try:
                self.icon.stop()
            except Exception:
                pass
