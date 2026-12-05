"""Colors, fonts and small shared widgets."""
import tkinter as tk
from tkinter import ttk

BG = "#0d1110"
PANEL = "#0a0e0d"
CARD = "#141b18"
CARD_HOVER = "#1a2420"
SCREEN = "#10201a"
BORDER = "#21302a"
ACCENT = "#2BD67A"
ACCENT_HOVER = "#20B86A"
ACCENT_DARK = "#06261a"     # text on a green button
ACCENT_LINE = "#1f5a3c"     # green border (semi-dark)
GREEN = "#1f9d5c"
ORANGE = "#fb8c00"
GRAY = "#5f7469"
TEXT = "#e8f2ec"
MUTED = "#8da397"
FONT = "Segoe UI"


def setup_styles(root):
    st = ttk.Style(root)
    try:
        st.theme_use("clam")
    except tk.TclError:
        pass
    st.configure("Treeview", background=CARD, fieldbackground=CARD, foreground=TEXT,
                 rowheight=26, borderwidth=0, font=(FONT, 10))
    st.configure("Treeview.Heading", background=PANEL, foreground=MUTED, relief="flat",
                 font=(FONT, 9, "bold"))
    st.map("Treeview", background=[("selected", ACCENT)], foreground=[("selected", ACCENT_DARK)])
    st.map("Treeview.Heading", background=[("active", CARD_HOVER)])
    st.configure("Dark.Horizontal.TProgressbar", troughcolor=CARD, background=ACCENT,
                 bordercolor=CARD, lightcolor=ACCENT, darkcolor=ACCENT)
    st.configure("Vertical.TScrollbar", background=CARD, troughcolor=BG, bordercolor=BG,
                 arrowcolor=MUTED)


def button(parent, text, cmd, kind="accent", **kw):
    colors = {"accent": (ACCENT, ACCENT_HOVER), "dark": (CARD, CARD_HOVER),
              "green": (GREEN, "#2e7d32"), "panel": (PANEL, CARD_HOVER)}
    bg, hover = colors[kind]
    font = kw.pop("font", (FONT, 10, "bold"))
    padx = kw.pop("padx", 14)
    pady = kw.pop("pady", 6)
    fg = ACCENT_DARK if kind == "accent" else TEXT
    b = tk.Label(parent, text=text, bg=bg, fg=fg, font=font, padx=padx, pady=pady,
                 cursor="hand2", **kw)
    b._enabled = True

    def click(_e):
        if b._enabled:
            cmd()

    b.bind("<Button-1>", click)
    b.bind("<Enter>", lambda e: b._enabled and b.config(bg=hover))
    b.bind("<Leave>", lambda e: b.config(bg=bg))
    return b


def entry(parent, width=24, show=None, font_size=11):
    return tk.Entry(parent, width=width, show=show or "", font=(FONT, font_size), bg=CARD, fg=TEXT,
                    insertbackground=TEXT, relief="flat", highlightthickness=1,
                    highlightbackground=BORDER, highlightcolor=ACCENT)


def label(parent, text="", size=10, bold=False, color=TEXT, bg=PANEL, **kw):
    return tk.Label(parent, text=text, bg=bg, fg=color,
                    font=(FONT, size, "bold" if bold else "normal"), **kw)


def checkbox(parent, text, var, bg=PANEL, command=None):
    return tk.Checkbutton(parent, text=text, variable=var, bg=bg, fg=TEXT, selectcolor=CARD,
                          activebackground=bg, activeforeground=TEXT, font=(FONT, 10),
                          anchor="w", command=command, highlightthickness=0, bd=0)


def radio(parent, text, var, value, bg=PANEL):
    return tk.Radiobutton(parent, text=text, variable=var, value=value, bg=bg, fg=TEXT,
                          selectcolor=CARD, activebackground=bg, activeforeground=TEXT,
                          font=(FONT, 10), anchor="w", highlightthickness=0, bd=0)


def center(win, parent=None, dy=3):
    win.update_idletasks()
    w, h = win.winfo_width(), win.winfo_height()
    if parent is not None and parent.winfo_viewable():
        x = parent.winfo_rootx() + (parent.winfo_width() - w) // 2
        y = parent.winfo_rooty() + (parent.winfo_height() - h) // dy
    else:
        x = (win.winfo_screenwidth() - w) // 2
        y = (win.winfo_screenheight() - h) // dy
    win.geometry(f"+{max(0, x)}+{max(0, y)}")


def dialog(parent, title):
    w = tk.Toplevel(parent, bg=PANEL)
    w.title(title)
    w.resizable(False, False)
    if parent is not None and parent.winfo_viewable():
        w.transient(parent)
    w.attributes("-topmost", True)
    return w


def card(parent, bg=None, line=None, **kw):
    """Bordered card (1px line)."""
    return tk.Frame(parent, bg=bg or CARD, highlightthickness=1,
                    highlightbackground=line or BORDER, highlightcolor=line or BORDER, **kw)


def brand(parent, size, bg=None):
    """"Samir" white + "Beam" green title (two labels on one line)."""
    f = tk.Frame(parent, bg=bg or BG)
    tk.Label(f, text="Samir", bg=bg or BG, fg=TEXT, font=(FONT, size, "bold"), bd=0, padx=0).pack(side="left")
    tk.Label(f, text="Beam", bg=bg or BG, fg=ACCENT, font=(FONT, size, "bold"), bd=0, padx=0).pack(side="left")
    return f
