// Colors, fonts, the logo and small shared widgets — the same look as the Python version (ui_theme.py).
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace SamirBeam
{
    static class T
    {
        // Themeable palette (mutable): set by ApplyTheme(). Defaults = dark + green.
        public static Color Bg = C("#0d1110");
        public static Color Panel = C("#0a0e0d");
        public static Color Card = C("#141b18");
        public static Color CardHover = C("#1a2420");
        public static Color Screen = C("#10201a");
        public static Color Border = C("#21302a");
        public static Color Accent = C("#2BD67A");
        public static Color AccentHover = C("#20B86A");
        public static Color AccentDark = C("#06261a");     // text on an accent button
        public static Color AccentLine = C("#1f5a3c");     // accent border (semi-dark)
        public static Color Green = C("#1f9d5c");
        public static Color GreenHover = C("#2e7d32");
        public static Color Orange = C("#fb8c00");
        public static Color Gray = C("#5f7469");
        public static Color Text = C("#e8f2ec");
        public static Color Muted = C("#8da397");
        public static Color Red = C("#b71c1c");
        public const string FontName = "Segoe UI";

        // ---- Theme engine ----
        public static int ThemeMode = 0;     // 0 = Qaranlıq (dark), 1 = Tünd-boz (mid), 2 = Açıq (light)
        public static int AccentIndex = 0;   // 0 green, 1 blue, 2 purple, 3 orange, 4 pink, 5 teal

        // per mode: Bg, Panel, Card, CardHover, Screen, Border, Text, Muted, Gray
        static readonly string[][] ModePal =
        {
            new[] { "#0d1110", "#0a0e0d", "#141b18", "#1a2420", "#10201a", "#21302a", "#e8f2ec", "#8da397", "#5f7469" },
            new[] { "#171b21", "#12161c", "#20262f", "#28303a", "#141a20", "#333b45", "#eef2f6", "#9aa7b4", "#6b7681" },
            new[] { "#f4f6f8", "#eceff2", "#ffffff", "#e9edf1", "#e3e8ec", "#d7dde3", "#1b232a", "#5f6b76", "#9aa7b4" },
        };
        // per accent: Accent, AccentHover, AccentDark (text-on-accent), AccentLine (dim border)
        static readonly string[][] AccPal =
        {
            new[] { "#2BD67A", "#20B86A", "#06261a", "#1f5a3c" },
            new[] { "#3B9EFF", "#2F86E0", "#04203b", "#1f4a6e" },
            new[] { "#A878FF", "#8F5CF0", "#1e0f3b", "#432a6e" },
            new[] { "#FB8C00", "#E07D00", "#3b1e00", "#6e4a1f" },
            new[] { "#FF5C8A", "#E8477A", "#3b0f1d", "#6e2a40" },
            new[] { "#28D3C7", "#1FB6AB", "#04302d", "#1f5a55" },
        };

        public static readonly string[] ModeNames = { "Qaranlıq", "Tünd-boz", "Açıq" };
        public static readonly string[] ModeNamesEn = { "Dark", "Dim", "Light" };
        public static Color AccentOf(int i) => C(AccPal[Math.Max(0, Math.Min(AccPal.Length - 1, i))][0]);
        public static int AccentCount => AccPal.Length;

        public static void ApplyTheme(int mode, int acc)
        {
            ThemeMode = Math.Max(0, Math.Min(ModePal.Length - 1, mode));
            AccentIndex = Math.Max(0, Math.Min(AccPal.Length - 1, acc));
            var m = ModePal[ThemeMode];
            Bg = C(m[0]); Panel = C(m[1]); Card = C(m[2]); CardHover = C(m[3]); Screen = C(m[4]);
            Border = C(m[5]); Text = C(m[6]); Muted = C(m[7]); Gray = C(m[8]);
            var a = AccPal[AccentIndex];
            Accent = C(a[0]); AccentHover = C(a[1]); AccentDark = C(a[2]); AccentLine = C(a[3]);
            Green = Accent; GreenHover = AccentHover;   // success/positive follows the accent
        }

        /// <summary>Screen scale (1.0 at 100 %, 1.5 at 150 %) — pixel sizes are multiplied by it.</summary>
        public static float Scale = 1f;

        public static void InitScale()
        {
            try
            {
                using var g = Graphics.FromHwnd(IntPtr.Zero);
                Scale = Math.Max(1f, g.DpiX / 96f);
            }
            catch { Scale = 1f; }
        }

        public static int D(double px) => (int)Math.Round(px * Scale);

        public static Color C(string hex)
        {
            hex = hex.TrimStart('#');
            return Color.FromArgb(Convert.ToInt32(hex.Substring(0, 2), 16), Convert.ToInt32(hex.Substring(2, 2), 16),
                                  Convert.ToInt32(hex.Substring(4, 2), 16));
        }

        /// <summary>Color fade from a to b (k = 0 → a, 1 → b).</summary>
        public static Color Mix(Color a, Color b, double k)
        {
            k = Math.Max(0, Math.Min(1, k));
            return Color.FromArgb((int)(a.R + (b.R - a.R) * k), (int)(a.G + (b.G - a.G) * k), (int)(a.B + (b.B - a.B) * k));
        }

        static readonly Dictionary<(float, bool), Font> Fonts = new Dictionary<(float, bool), Font>();

        public static Font F(float size, bool bold = false)
        {
            lock (Fonts)
            {
                if (!Fonts.TryGetValue((size, bold), out var f))
                {
                    f = new Font(FontName, size, bold ? FontStyle.Bold : FontStyle.Regular);
                    Fonts[(size, bold)] = f;
                }
                return f;
            }
        }

        // ------------------------------------------------ widgets
        public static FlatButton Button(string text, Action cmd, string kind = "accent", float size = 10, bool bold = true,
                                        int padx = 14, int pady = 6)
        {
            return new FlatButton(text, cmd, kind, size, bold, padx, pady);
        }

        public static Label Label(string text, float size = 10, bool bold = false, Color? color = null, Color? bg = null)
        {
            return new Label
            {
                Text = text, AutoSize = true, Font = F(size, bold), ForeColor = color ?? Text,
                BackColor = bg ?? Color.Transparent, Margin = new Padding(0), UseMnemonic = false,
            };
        }

        public static TextBox Entry(int widthChars, bool password = false, float size = 11)
        {
            var e = new TextBox
            {
                Font = F(size), BackColor = Card, ForeColor = Text, BorderStyle = BorderStyle.FixedSingle,
                UseSystemPasswordChar = password, Margin = new Padding(0),
            };
            e.Width = TextRenderer.MeasureText(new string('0', Math.Max(2, widthChars)), e.Font).Width + D(8);
            return e;
        }

        public static CheckBox Check(string text, bool value, Color? bg = null)
        {
            return new CheckBox
            {
                Text = text, Checked = value, AutoSize = true, Font = F(10), ForeColor = Text,
                BackColor = bg ?? Panel, Margin = new Padding(0, D(1), 0, D(1)), UseMnemonic = false,
                FlatStyle = FlatStyle.Standard, Cursor = Cursors.Hand,
            };
        }

        public static RadioButton Radio(string text, bool value, Color? bg = null)
        {
            return new RadioButton
            {
                Text = text, Checked = value, AutoSize = true, Font = F(10), ForeColor = Text,
                BackColor = bg ?? Panel, Margin = new Padding(0, D(1), 0, D(1)), UseMnemonic = false, Cursor = Cursors.Hand,
            };
        }

        /// <summary>Vertical stack panel (like Tk pack side=top).</summary>
        public static FlowLayoutPanel Stack(Color bg, Padding pad)
        {
            return new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = bg, Padding = pad, Margin = new Padding(0),
            };
        }

        /// <summary>Horizontal row panel (like Tk pack side=left).</summary>
        public static FlowLayoutPanel Row(Color bg)
        {
            return new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = bg, Padding = new Padding(0), Margin = new Padding(0),
            };
        }

        // ------------------------------------------------ the logo (app.ico — the same file as the Python version)
        static Icon baseIcon;

        static Icon BaseIcon()
        {
            if (baseIcon != null) return baseIcon;
            try
            {
                using var s = typeof(T).Assembly.GetManifestResourceStream("app.ico");
                if (s != null) baseIcon = new Icon(s);
            }
            catch { }
            return baseIcon;
        }

        /// <summary>The SamirBeam logo as a bitmap; dot = small status dot in the corner (tray).</summary>
        public static Bitmap Logo(int size, Color? dot = null)
        {
            var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                Bitmap src = null;
                try
                {
                    var ic = BaseIcon();
                    if (ic != null)
                    {
                        int want = size <= 16 ? 16 : size <= 24 ? 24 : size <= 32 ? 32 : size <= 48 ? 48 : size <= 64 ? 64 : size <= 128 ? 128 : 256;
                        using var sized = new Icon(ic, want, want);
                        src = sized.ToBitmap();
                    }
                }
                catch { src = null; }
                if (src != null)
                {
                    g.DrawImage(src, new Rectangle(0, 0, size, size));
                    src.Dispose();
                }
                else
                    DrawLogo(g, size);
                if (dot != null)
                {
                    float r = size / 4f;
                    using var b = new SolidBrush(dot.Value);
                    using var p = new Pen(Color.White, Math.Max(1f, size / 32f));
                    g.FillEllipse(b, size - r - 2, size - r - 2, r, r);
                    g.DrawEllipse(p, size - r - 2, size - r - 2, r, r);
                }
            }
            return bmp;
        }

        /// <summary>Fallback (no icon resource): the same drawing as tray.make_icon_image.</summary>
        static void DrawLogo(Graphics g, int S)
        {
            using (var path = RoundRect(new RectangleF(2, 2, S - 5, S - 5), S / 5f))
            using (var b = new SolidBrush(C("#0F1711")))
                g.FillPath(b, path);
            float cx = S * 0.44f, cy = S * 0.52f;
            using (var glow = new GraphicsPath())
            {
                float gr = S * 0.42f;
                glow.AddEllipse(cx - gr, cy - gr, gr * 2, gr * 2);
                using var pb = new PathGradientBrush(glow)
                {
                    CenterColor = Color.FromArgb(140, 43, 214, 122),
                    SurroundColors = new[] { Color.FromArgb(0, 43, 214, 122) },
                };
                g.FillPath(pb, glow);
            }
            using (var b1 = new SolidBrush(Color.FromArgb(170, 43, 214, 122)))
                g.FillPolygon(b1, new[] { new PointF(cx, cy), new PointF(S * 0.88f, S * 0.26f), new PointF(S * 0.88f, S * 0.78f) });
            using (var b2 = new SolidBrush(Color.FromArgb(150, 150, 255, 205)))
                g.FillPolygon(b2, new[] { new PointF(cx, cy), new PointF(S * 0.74f, S * 0.40f), new PointF(S * 0.74f, S * 0.64f) });
            using (var f = new Font(FontName, S * 0.6f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("S", f, Brushes.White, new RectangleF(S * 0.40f - S * 0.4f, cy - S * 0.42f, S * 0.8f, S * 0.84f), sf);
            float r = Math.Max(2, S / 22f);
            g.FillEllipse(Brushes.White, cx - r, cy - r, r * 2, r * 2);
        }

        public static GraphicsPath RoundRect(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0.5f)
            {
                p.AddRectangle(r);
                return p;
            }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        public static Icon IconOf(Bitmap bmp)
        {
            IntPtr h = bmp.GetHicon();
            try
            {
                using var tmp = Icon.FromHandle(h);
                return (Icon)tmp.Clone();
            }
            finally { DestroyIcon(h); }
        }

        public static Icon AppIcon(int size = 64, Color? dot = null)
        {
            if (dot == null && BaseIcon() != null)
            {
                try { return new Icon(BaseIcon(), size, size); } catch { }
            }
            using var b = Logo(size, dot);
            return IconOf(b);
        }

        // ------------------------------------------------ windows
        /// <summary>Centers a window on its parent (or on the screen), 1/3 from the top like the Python version.</summary>
        public static void Center(Form w, Form parent = null, int dy = 3)
        {
            Rectangle area;
            if (parent != null && parent.Visible && parent.WindowState != FormWindowState.Minimized)
                area = parent.Bounds;
            else
                area = System.Windows.Forms.Screen.FromPoint(Cursor.Position).WorkingArea;
            int x = area.X + (area.Width - w.Width) / 2;
            int y = area.Y + (area.Height - w.Height) / dy;
            var wa = System.Windows.Forms.Screen.FromRectangle(area).WorkingArea;
            x = Math.Max(wa.X, Math.Min(x, wa.Right - w.Width));
            y = Math.Max(wa.Y, Math.Min(y, wa.Bottom - w.Height));
            w.StartPosition = FormStartPosition.Manual;
            w.Location = new Point(x, y);
        }

        /// <summary>Dark title bar (Windows 10 2004+ / 11) — matches the dark window.</summary>
        public static void DarkTitle(Form f)
        {
            try
            {
                int on = 1;
                if (DwmSetWindowAttribute(f.Handle, 20, ref on, 4) != 0)
                    DwmSetWindowAttribute(f.Handle, 19, ref on, 4);
            }
            catch { }
        }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    }

    /// <summary>Flat label-style button (Tk Label + hover), like ui_theme.button.</summary>
    sealed class FlatButton : Label
    {
        Color bg, hover;
        readonly Action cmd;
        bool on = true;

        public FlatButton(string text, Action cmd, string kind, float size, bool bold, int padx, int pady)
        {
            this.cmd = cmd;
            SetKind(kind);
            Text = text;
            AutoSize = true;
            UseMnemonic = false;
            Font = T.F(size, bold);
            Padding = new Padding(T.D(padx), T.D(pady), T.D(padx), T.D(pady));
            Margin = new Padding(0);
            Cursor = Cursors.Hand;
            TextAlign = ContentAlignment.MiddleCenter;
            MouseEnter += (s, e) => { if (on) BackColor = hover; };
            MouseLeave += (s, e) => BackColor = bg;
            MouseClick += (s, e) =>
            {
                if (on && e.Button == MouseButtons.Left) cmd?.Invoke();
            };
        }

        public void SetKind(string kind)
        {
            switch (kind)
            {
                case "dark": bg = T.Card; hover = T.CardHover; ForeColor = T.Text; break;
                case "green": bg = T.Green; hover = T.GreenHover; ForeColor = T.Text; break;
                case "panel": bg = T.Panel; hover = T.CardHover; ForeColor = T.Text; break;
                case "orange": bg = T.Orange; hover = T.Mix(T.Orange, Color.Black, 0.15); ForeColor = T.AccentDark; break;
                case "gray": bg = T.Gray; hover = T.Mix(T.Gray, Color.White, 0.1); ForeColor = Color.White; break;
                case "red": bg = T.Red; hover = T.C("#d32f2f"); ForeColor = Color.White; break;
                default: bg = T.Accent; hover = T.AccentHover; ForeColor = T.AccentDark; break;
            }
            BackColor = bg;
        }

        public bool On
        {
            get => on;
            set
            {
                on = value;
                Cursor = value ? Cursors.Hand : Cursors.Default;
                ForeColor = value ? (bg == T.Accent ? T.AccentDark : (bg == T.Orange ? T.AccentDark : T.Text)) : T.Gray;
                BackColor = bg;
            }
        }
    }

    /// <summary>Card with a 1 px border (ui_theme.card).</summary>
    class CardPanel : Panel
    {
        public Color Line = T.Border;

        public CardPanel()
        {
            BackColor = T.Card;
            DoubleBuffered = true;
            SetStyle(ControlStyles.ResizeRedraw, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var p = new Pen(Line);
            e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        }
    }

    /// <summary>Base for the small dark dialogs (ui_theme.dialog): fixed size, topmost, Esc closes.</summary>
    class DarkDialog : Form
    {
        protected readonly FlowLayoutPanel Body;

        public DarkDialog(string title)
        {
            Text = title;
            BackColor = T.Panel;
            ForeColor = T.Text;
            Font = T.F(10);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            // not topmost: a message box opened from it (or from the main window) must be able to come in front
            TopMost = false;
            KeyPreview = true;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Icon = T.AppIcon(32);
            Body = T.Stack(T.Panel, new Padding(T.D(20), T.D(12), T.D(20), T.D(14)));
            Controls.Add(Body);
            KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Escape) Close();
            };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            T.DarkTitle(this);
        }

        /// <summary>A right-aligned row of buttons at the bottom (Save on the right, Cancel to its left).</summary>
        protected FlowLayoutPanel ButtonRow(params FlatButton[] rightToLeft)
        {
            var row = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.RightToLeft, WrapContents = false, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = T.Panel, Margin = new Padding(0, T.D(14), 0, 0),
                Anchor = AnchorStyles.Right,
            };
            foreach (var b in rightToLeft)
            {
                b.Margin = new Padding(T.D(8), 0, 0, 0);
                row.Controls.Add(b);
            }
            return row;
        }

        /// <summary>Makes the bottom button row span the dialog width (so it sits on the right).</summary>
        protected void StretchRow(Control row)
        {
            Shown += (s, e) =>
            {
                row.MinimumSize = new Size(Body.ClientSize.Width - Body.Padding.Horizontal, 0);
            };
        }
    }
}
