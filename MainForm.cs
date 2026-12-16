// Main window (the same layout as the Python version, ui_main.py): a left icon rail, "This computer" dashboard,
// the connect bar and the "My devices" cards. Also: tray icon, the host (this computer is controlled),
// connecting to other computers / phones, automatic reconnect, clipboard sharing, Administrator mode.
using System.Drawing.Drawing2D;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace SamirBeam
{
    sealed class MenuColors : ProfessionalColorTable
    {
        public override Color MenuStripGradientBegin => T.Panel;
        public override Color MenuStripGradientEnd => T.Panel;
        public override Color ToolStripDropDownBackground => T.Card;
        public override Color ImageMarginGradientBegin => T.Card;
        public override Color ImageMarginGradientMiddle => T.Card;
        public override Color ImageMarginGradientEnd => T.Card;
        public override Color MenuItemSelected => T.CardHover;
        public override Color MenuItemSelectedGradientBegin => T.CardHover;
        public override Color MenuItemSelectedGradientEnd => T.CardHover;
        public override Color MenuItemBorder => T.AccentLine;
        public override Color MenuBorder => T.Border;
        public override Color SeparatorDark => T.Border;
        public override Color SeparatorLight => T.Card;
        public override Color CheckBackground => T.AccentLine;
        public override Color CheckSelectedBackground => T.AccentLine;
        public override Color CheckPressedBackground => T.AccentLine;

        public static ContextMenuStrip Menu()
        {
            return new ContextMenuStrip
            {
                Renderer = new ToolStripProfessionalRenderer(new MenuColors()), BackColor = T.Card, ForeColor = T.Text, Font = T.F(9.5f),
                ShowImageMargin = false, ShowCheckMargin = true,
            };
        }

        public static ToolStripMenuItem Item(string text, Action click)
        {
            var it = new ToolStripMenuItem(text) { ForeColor = T.Text };
            it.Click += (s, e) => click();
            return it;
        }
    }

    /// <summary>One device card (screen area with an icon, status dot, name, address, last seen).</summary>
    sealed class DeviceCard : Control
    {
        public Device It;
        public Color DotColor = T.Gray;
        public string StatusText = "";
        bool hover;

        public DeviceCard(Device it)
        {
            It = it;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Height = T.D(206);
            MouseEnter += (s, e) => { hover = true; Invalidate(); };
            MouseLeave += (s, e) => { hover = false; Invalidate(); };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var bg = hover ? T.CardHover : T.Card;
            g.Clear(bg);
            using (var p = new Pen(T.Border)) g.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
            int pad = T.D(10);
            var scr = new Rectangle(pad, pad, Width - 2 * pad, T.D(96));
            using (var b = new SolidBrush(T.Screen)) g.FillRectangle(b, scr);
            using (var ef = new Font("Segoe UI Emoji", 26f))
                TextRenderer.DrawText(g, It.IsPhone ? "📱" : "🖥", ef, scr, T.Text,
                                      TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            int x = T.D(12), y = scr.Bottom + T.D(6);
            var dotF = T.F(10);
            var dotSize = TextRenderer.MeasureText(g, "●", dotF, Size.Empty, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, "●", dotF, new Point(x, y), DotColor, TextFormatFlags.NoPadding);
            var stRect = new Rectangle(x + dotSize.Width + T.D(3), y + T.D(2), Width - x - dotSize.Width - T.D(14), T.D(18));
            TextRenderer.DrawText(g, StatusText, T.F(8), stRect, T.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            y += Math.Max(dotSize.Height, T.D(20));
            var nameF = T.F(11, true);
            var nameRect = new Rectangle(x, y, Width - 2 * x, T.D(24));
            TextRenderer.DrawText(g, It.Name, nameF, nameRect, T.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            y += T.D(24);
            int? defPort = It.Type == "pc" ? AppInfo.DefaultPort : (int?)null;
            string addr = It.Host + (defPort == It.Port ? "" : $":{It.Port}") + (string.IsNullOrEmpty(It.Pw) ? "" : "  🔒");
            TextRenderer.DrawText(g, addr, T.F(9), new Rectangle(x, y, Width - 2 * x, T.D(20)), T.Muted,
                                  TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            y += T.D(20);
            TextRenderer.DrawText(g, Fmt.Ago(It.Last), T.F(8), new Rectangle(x, y, Width - 2 * x, T.D(18)), T.Muted,
                                  TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }
    }

    sealed class MainForm : Form, IHostCallbacks
    {
        const int PingEvery = 10;

        public Settings Settings { get; }
        public DeviceStore Store { get; } = new DeviceStore();
        readonly bool startHidden;
        bool allowShow;
        bool quitting;
        HostServer host;
        string hostError;
        string hostSession;
        ActiveBanner banner;
        System.Windows.Forms.Timer endTimer;
        readonly List<ViewerForm> viewers = new List<ViewerForm>();
        readonly HashSet<ViewerForm> reconnecting = new HashSet<ViewerForm>();
        readonly Dictionary<string, string> status = new Dictionary<string, string>();
        readonly Dictionary<string, string> reasons = new Dictionary<string, string>();
        readonly Dictionary<string, (long Pct, bool Charging)?> battery = new Dictionary<string, (long, bool)?>();
        readonly Dictionary<string, DeviceCard> cards = new Dictionary<string, DeviceCard>();
        readonly object stLk = new object();
        bool connecting;
        readonly AutoResetEvent pingWake = new AutoResetEvent(false);
        List<string> ips = Net.LocalIps();
        string lastClip;
        bool? adminMode;
        int cols;
        readonly NotifyIcon tray;
        readonly ContextMenuStrip trayMenu;
        string trayState = "";
        readonly System.Windows.Forms.Timer ipTimer, updateTimer;
        Updater.Release pendingUpdate;            // found, waiting until no one is connected
        bool updating;
        double lastUpdateCheck;

        // controls (rebuilt when the language changes)
        Label lblName, lblIp, lblIpHint, lblHost, lblMode, statusbar, statShare, statCount, sw;
        FlatButton pwBtn;
        TextBox addr;
        Panel grid;

        public MainForm(Settings settings, Socket instanceSock, bool startHidden)
        {
            Settings = settings;
            this.startHidden = startHidden;
            Fx.Init(settings);
            Text = AppInfo.Name;
            Icon = T.AppIcon(64);
            BackColor = T.Bg;
            ForeColor = T.Text;
            Font = T.F(10);
            AutoScaleMode = AutoScaleMode.None;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(T.D(1000), T.D(640));
            MinimumSize = new Size(T.D(780), T.D(480));
            DoubleBuffered = true;

            trayMenu = MenuColors.Menu();
            tray = new NotifyIcon { Text = AppInfo.Name, Visible = true, ContextMenuStrip = trayMenu };
            tray.DoubleClick += (s, e) => ShowMain();
            tray.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left) ShowMain();
            };
            BuildTrayMenu();
            SetTrayState("idle");

            BuildUi();
            _ = Handle;                                  // window handle now, on the UI thread (network threads post to it)
            SingleInstance.Listen(instanceSock, () => Post(ShowMain));
            Autostart.Refresh();

            ipTimer = new System.Windows.Forms.Timer { Interval = 30000 };
            ipTimer.Tick += (s, e) =>
            {
                var n = Net.LocalIps();
                if (!n.SequenceEqual(ips))
                {
                    ips = n;
                    UpdateHostPanel();
                }
            };
            ipTimer.Start();

            // updates: first check 30 s after start, then every 6 hours (an update found waits until no one is connected)
            updateTimer = new System.Windows.Forms.Timer { Interval = 30000 };
            updateTimer.Tick += (s, e) =>
            {
                updateTimer.Interval = 60000;
                if (pendingUpdate != null) TryAutoInstall();
                else if (Settings.Bool("auto_update", true) && Clock.Now() - lastUpdateCheck > 6 * 3600) CheckUpdates(false);
            };
            updateTimer.Start();

            StartHost();
            RefreshCards();
            new Thread(ApplyUacMode) { IsBackground = true, Name = "uac" }.Start();
            new Thread(Pinger) { IsBackground = true, Name = "pinger" }.Start();

            if (!startHidden)
            {
                allowShow = false;
                var sp = new SplashForm(() => Post(ShowMain));
                sp.Show();
                var t = new System.Windows.Forms.Timer { Interval = 4500 };
                t.Tick += (s, e) =>
                {
                    t.Stop();
                    t.Dispose();
                    RunSetupCheck(false);
                };
                t.Start();
            }
        }

        // ------------------------------------------------------------ threads → UI
        public void Post(Action a)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(() =>
                {
                    try { a(); }
                    catch (Exception ex) { Log.Error("UI: " + ex); }
                }));
            }
            catch { }
        }

        /// <summary>Runs a function on the UI thread and waits for its result (from a network thread).</summary>
        T2 AskBlocking<T2>(Func<T2> fn)
        {
            if (!InvokeRequired) return fn();
            try { return (T2)Invoke(fn); }
            catch { return default; }
        }

        // ------------------------------------------------------------ hidden start (tray)
        protected override void SetVisibleCore(bool value)
        {
            if (!allowShow)
            {
                value = false;
                if (!IsHandleCreated) CreateHandle();
            }
            base.SetVisibleCore(value);
        }

        public void ShowMain()
        {
            allowShow = true;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            TopMost = true;
            Activate();
            BringToFront();
            TopMost = false;
            addr?.Focus();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            T.DarkTitle(this);
            try { Native.AddClipboardFormatListener(Handle); } catch { }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            try { Native.RemoveClipboardFormatListener(Handle); } catch { }
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_CLIPBOARDUPDATE) SyncClipboardNow();
            base.WndProc(ref m);
        }

        // ------------------------------------------------------------ tray
        void BuildTrayMenu()
        {
            trayMenu.Items.Clear();
            var open = MenuColors.Item(L.T("SamirBeam-u aç", "Open SamirBeam"), ShowMain);
            open.Font = T.F(9.5f, true);
            trayMenu.Items.Add(open);
            var allow = MenuColors.Item(L.T("Uzaqdan girişə icazə", "Allow remote access"), ToggleHost);
            trayMenu.Items.Add(allow);
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(MenuColors.Item(L.T("Çıxış", "Exit"), Quit));
            trayMenu.Opening += (s, e) => allow.Checked = Settings.HostEnabled;
        }

        void SetTrayState(string state)
        {
            if (state == trayState) return;
            trayState = state;
            Color dot = state == "active" ? T.C("#ffeb3b") : state == "off" ? T.C("#6b7280") : T.C("#43a047");
            string title = state switch
            {
                "active" => L.T("SamirBeam — UZAQDAN İDARƏ AKTİVDİR", "SamirBeam — REMOTE CONTROL ACTIVE"),
                "off" => L.T("SamirBeam — uzaqdan giriş bağlıdır", "SamirBeam — remote access is off"),
                _ => L.T("SamirBeam — girişə açıqdır", "SamirBeam — open to access"),
            };
            try
            {
                var old = tray.Icon;
                using (var bmp = T.Logo(32, dot)) tray.Icon = T.IconOf(bmp);
                old?.Dispose();
                tray.Text = title.Length > 63 ? title.Substring(0, 63) : title;
            }
            catch { }
        }

        void Notify(string text)
        {
            try { tray.ShowBalloonTip(4000, AppInfo.Name, text, ToolTipIcon.Info); } catch { }
        }

        // ------------------------------------------------------------ interface
        Label RailIcon(Panel rail, string sym, Action cmd, bool active = false)
        {
            var b = new Label
            {
                Text = sym, Dock = DockStyle.Top, Height = T.D(52), TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI Symbol", 16f), ForeColor = active ? T.Accent : T.Muted, BackColor = T.Panel,
                Cursor = Cursors.Hand, UseMnemonic = false,
            };
            b.MouseEnter += (s, e) => b.ForeColor = T.Accent;
            b.MouseLeave += (s, e) => b.ForeColor = active ? T.Accent : T.Muted;
            b.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left) cmd();
            };
            return b;
        }

        static Control Wide(Control c, Padding margin)
        {
            c.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            c.Margin = margin;
            return c;
        }

        void BuildUi()
        {
            SuspendLayout();
            Controls.Clear();
            cards.Clear();

            // --- status bar
            statusbar = new Label
            {
                Text = L.T("Hazır", "Ready"), Dock = DockStyle.Bottom, Height = T.D(28), BackColor = T.Panel, ForeColor = T.Muted,
                Font = T.F(9), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(T.D(14), 0, T.D(14), 0),
                AutoEllipsis = true, UseMnemonic = false,
            };

            // --- left icon rail
            var rail = new Panel { Dock = DockStyle.Left, Width = T.D(66), BackColor = T.Panel };
            var langBtn = T.Button(L.Lang == "az" ? "EN" : "AZ", SwitchLang, "panel", 8, true, 6, 2);
            var langWrap = new Panel { Dock = DockStyle.Bottom, Height = T.D(56), BackColor = T.Panel };
            langWrap.Controls.Add(langBtn);
            langWrap.Resize += (s, e) => langBtn.Location = new Point((langWrap.Width - langBtn.Width) / 2, (langWrap.Height - langBtn.Height) / 2);
            var menuIcon = RailIcon(rail, "☰", () => { });
            menuIcon.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left) MainMenu(menuIcon.PointToScreen(e.Location));
            };
            var gear = RailIcon(rail, "⚙", OpenSettings);
            var home = RailIcon(rail, "⬛", () => { }, true);
            var logo = new PictureBox
            {
                Dock = DockStyle.Top, Height = T.D(74), Image = T.Logo(T.D(38)), SizeMode = PictureBoxSizeMode.CenterImage,
                BackColor = T.Panel,
            };
            // Dock=Top stacks in reverse add order: add the lowest first
            rail.Controls.Add(menuIcon);
            rail.Controls.Add(gear);
            rail.Controls.Add(home);
            rail.Controls.Add(logo);
            rail.Controls.Add(langWrap);

            // --- main area
            var main = new Panel { Dock = DockStyle.Fill, BackColor = T.Bg };
            var top = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1,
                BackColor = T.Bg, Padding = new Padding(T.D(16), T.D(14), T.D(16), 0),
            };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            var htop = T.Row(T.Bg);
            var brand = T.Row(T.Bg);
            brand.Controls.Add(T.Label("Samir", 17, true, T.Text, T.Bg));
            var beamLbl = T.Label("Beam", 17, true, T.Accent, T.Bg);
            beamLbl.Margin = new Padding(-T.D(6), 0, 0, 0);
            brand.Controls.Add(beamLbl);
            htop.Controls.Add(brand);
            var ver = T.Label($"v{AppInfo.Version}" + (Elevation.IsAdmin ? "  · ADMIN" : ""), 8, false, T.Gray, T.Bg);
            ver.Margin = new Padding(T.D(8), T.D(12), 0, 0);
            htop.Controls.Add(ver);
            top.Controls.Add(Wide(htop, new Padding(T.D(4), 0, 0, 0)));
            lblName = T.Label("", 9, false, T.Muted, T.Bg);
            top.Controls.Add(Wide(lblName, new Padding(T.D(4), 0, 0, 0)));

            // stat tiles
            var stats = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, BackColor = T.Bg };
            for (int i = 0; i < 3; i++) stats.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
            statShare = StatTile(stats, L.T("Paylaşım", "Sharing"), out _);
            statCount = StatTile(stats, L.T("Cihazlar", "Devices"), out _);
            var ipCard = StatTile(stats, L.T("Ünvanın", "Your address"), out var ipc);
            ipc.Line = T.AccentLine;
            lblIp = ipCard;
            var copy = T.Button(L.T("Kopyala", "Copy"), CopyIp, "dark", 8, true, 6, 1);
            copy.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
            ipc.Controls.Add(copy);
            ipc.Resize += (s, e) => copy.Location = new Point(ipc.Width - copy.Width - T.D(12), ipc.Height - copy.Height - T.D(12));
            top.Controls.Add(Wide(stats, new Padding(0, T.D(10), 0, T.D(2))));
            lblIpHint = T.Label("", 8, false, T.Orange, T.Bg);
            lblIpHint.MaximumSize = new Size(T.D(640), 0);
            top.Controls.Add(Wide(lblIpHint, new Padding(T.D(4), 0, 0, 0)));

            // host control card
            var hostbar = new CardPanel { Height = T.D(104) };
            var swTitle = T.Label(L.T("Uzaqdan girişə icazə", "Allow remote access"), 10, true, T.Text, T.Card);
            swTitle.Location = new Point(T.D(14), T.D(12));
            hostbar.Controls.Add(swTitle);
            sw = new Label
            {
                AutoSize = true, Font = T.F(9, true), ForeColor = Color.White, Padding = new Padding(T.D(10), T.D(3), T.D(10), T.D(3)),
                Cursor = Cursors.Hand, UseMnemonic = false,
            };
            sw.MouseClick += (s, e) => ToggleHost();
            hostbar.Controls.Add(sw);
            lblHost = T.Label("", 9, false, T.Text, T.Card);
            lblHost.Location = new Point(T.D(14), T.D(40));
            hostbar.Controls.Add(lblHost);
            lblMode = T.Label("", 9, false, T.Muted, T.Card);
            hostbar.Controls.Add(lblMode);
            pwBtn = T.Button("", ChangePassword, "dark", 9, true, 10, 3);
            hostbar.Controls.Add(pwBtn);
            hostbar.Resize += (s, e) => LayoutHostbar(hostbar);
            top.Controls.Add(Wide(hostbar, new Padding(0, T.D(8), 0, T.D(6))));

            // connect strip
            var conn = T.Row(T.Bg);
            var cl = T.Label(L.T("Uzaq ünvan:", "Remote address:"), 9, false, T.Muted, T.Bg);
            cl.Margin = new Padding(0, T.D(8), T.D(8), 0);
            conn.Controls.Add(cl);
            addr = T.Entry(24, false, 12);
            addr.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    ConnectFromBar();
                }
            };
            conn.Controls.Add(addr);
            var cb = T.Button(L.T("Qoşul  →", "Connect  →"), ConnectFromBar);
            cb.Margin = new Padding(T.D(6), 0, 0, 0);
            conn.Controls.Add(cb);
            top.Controls.Add(Wide(conn, new Padding(T.D(4), T.D(6), 0, T.D(4))));

            // devices header
            var head = new Panel { Height = T.D(34), BackColor = T.Bg };
            var hl = T.Label(L.T("Cihazlarım", "My devices"), 12, true, T.Text, T.Bg);
            hl.Location = new Point(T.D(2), T.D(4));
            head.Controls.Add(hl);
            var addPhone = T.Button(L.T("+ Telefon", "+ Phone"), () => OpenPhoneDialog(null), "dark", 9, true, 8, 3);
            var addPc = T.Button(L.T("+ Kompüter", "+ Computer"), AddPc, "dark", 9, true, 8, 3);
            head.Controls.Add(addPhone);
            head.Controls.Add(addPc);
            head.Resize += (s, e) =>
            {
                addPhone.Location = new Point(head.Width - addPhone.Width - T.D(2), T.D(4));
                addPc.Location = new Point(addPhone.Left - addPc.Width - T.D(6), T.D(4));
            };
            top.Controls.Add(Wide(head, new Padding(0, T.D(8), 0, T.D(4))));

            grid = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = T.Bg, Padding = new Padding(T.D(10), 0, T.D(10), T.D(10)) };
            grid.Resize += (s, e) => LayoutCards();
            main.Controls.Add(grid);
            main.Controls.Add(top);

            Controls.Add(main);
            Controls.Add(rail);
            Controls.Add(statusbar);
            ResumeLayout(true);
            UpdateHostPanel();
            RefreshCards();
        }

        Label StatTile(TableLayoutPanel stats, string title, out CardPanel card)
        {
            card = new CardPanel { Height = T.D(66), Dock = DockStyle.Fill, Margin = new Padding(T.D(4), 0, T.D(4), 0) };
            var t = T.Label(title, 8, false, T.Muted, T.Card);
            t.Location = new Point(T.D(12), T.D(10));
            card.Controls.Add(t);
            var val = T.Label("", 15, true, T.Text, T.Card);
            val.Location = new Point(T.D(12), T.D(28));
            card.Controls.Add(val);
            stats.Controls.Add(card);
            return val;
        }

        void LayoutHostbar(Panel hb)
        {
            sw.Location = new Point(hb.Width - sw.Width - T.D(14), T.D(10));
            lblHost.MaximumSize = new Size(Math.Max(T.D(200), hb.Width - T.D(28)), 0);
            pwBtn.Location = new Point(hb.Width - pwBtn.Width - T.D(14), hb.Height - pwBtn.Height - T.D(10));
            lblMode.Location = new Point(T.D(14), hb.Height - lblMode.Height - T.D(13));
        }

        void MainMenu(Point at)
        {
            var m = MenuColors.Menu();
            m.Items.Add(MenuColors.Item(L.T("Ayarlar", "Settings"), OpenSettings));
            m.Items.Add(MenuColors.Item(L.T("Gələn fayllar qovluğunu aç", "Open the incoming files folder"), OpenInbox));
            m.Items.Add(MenuColors.Item(L.T("Kompüter əlavə et…", "Add computer…"), AddPc));
            m.Items.Add(MenuColors.Item(L.T("Android telefon əlavə et…", "Add Android phone…"), () => OpenPhoneDialog(null)));
            m.Items.Add(MenuColors.Item(L.T("📱 Telefonu avtomatik qur (USB)…", "📱 Set up the phone automatically (USB)…"), () =>
            {
                var d = new AdbDialog();
                T.Center(d, this);
                d.Show(this);
            }));
            m.Items.Add(MenuColors.Item(L.T("Komponentləri yoxla (Firewall, qısayol)", "Check components (Firewall, shortcut)"), () => RunSetupCheck(true)));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(MenuColors.Item(L.T("Haqqında", "About"), About));
            m.Items.Add(MenuColors.Item(L.T("Çıxış", "Exit"), Quit));
            m.Closed += (s, e) => BeginInvoke(new Action(m.Dispose));
            m.Show(at);
        }

        void OpenSettings()
        {
            var d = new SettingsDialog(this);
            T.Center(d, this);
            d.ShowDialog(this);
            d.Dispose();
        }

        void OpenPhoneDialog(Device it)
        {
            var d = new PhoneDialog(this, it);
            T.Center(d, this);
            d.Show(this);
        }

        void About()
        {
            Ask.Info(this, $"{AppInfo.Name} v{AppInfo.Version}\n\n" + L.T(
                "Öz kompüterlərini və Android telefonunu internet üzərindən idarə etmək üçün.\nTelefon: SamirBeam APK / scrcpy.",
                "Control your own computers and Android phone over the internet.\nPhone: SamirBeam APK / scrcpy."));
        }

        public void SetStatus(string text, Color? color = null)
        {
            if (statusbar == null) return;
            statusbar.Text = text;
            statusbar.ForeColor = color ?? T.Muted;
        }

        void SwitchLang()
        {
            var n = L.Lang == "az" ? "en" : "az";
            Settings.Set("lang", n);
            L.Lang = n;
            BuildUi();
            BuildTrayMenu();
            var st = trayState;
            trayState = "";
            SetTrayState(st);
        }

        // ------------------------------------------------------------ setup check (Firewall, shortcut)
        static (string Az, string En) SetupText(string k) => k switch
        {
            "firewall" => ("Windows Firewall icazəsi — digər cihazlar bu kompüterə qoşula bilsin (bir dəfə \"Bəli\" soruşulacaq)",
                           "Windows Firewall rule — so other devices can connect to this computer (you'll be asked \"Yes\" once)"),
            _ => ("Masaüstündə və Start menyusunda SamirBeam qısayolu", "SamirBeam shortcut on the desktop and in the Start menu"),
        };

        List<string> SetupSkip()
        {
            var outp = new List<string>();
            try
            {
                var node = JsonNode.Parse(Settings.Str("setup_skip", "[]")) as JsonArray;
                if (node != null) foreach (var n in node) if (n != null) outp.Add(n.ToString());
            }
            catch { }
            return outp;
        }

        void SetSetupSkip(IEnumerable<string> keys)
        {
            var arr = new JsonArray();
            foreach (var k in keys.Distinct().OrderBy(x => x)) arr.Add((JsonNode)k);
            Settings.Set("setup_skip", arr);
        }

        void RunSetupCheck(bool manual)
        {
            var skipped = manual ? new List<string>() : SetupSkip();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                List<string> todo;
                try { todo = WinUtil.MissingComponents(skipped); }
                catch (Exception ex)
                {
                    Log.Error("setup check failed: " + ex.Message);
                    return;
                }
                if (todo.Count == 0)
                {
                    if (manual) Post(() => Ask.Info(this, L.T("✔ Bütün komponentlər yerindədir.", "✔ All components are in place.")));
                    return;
                }
                Post(() => SetupOffer(todo));
            });
        }

        void SetupOffer(List<string> todo)
        {
            var lines = string.Join("\n", todo.Select(k =>
            {
                var (az, en) = SetupText(k);
                return "• " + L.T(az, en);
            }));
            if (!Ask.YesNo(this, L.T("Bu kompüterdə SamirBeam üçün bunlar çatışmır:\n\n", "SamirBeam is missing these on this computer:\n\n") + lines +
                                 L.T("\n\nİndi avtomatik qurulsun?", "\n\nSet them up automatically now?")))
            {
                SetSetupSkip(SetupSkip().Concat(todo));
                SetStatus(L.T("Komponentlər qurulmadı — menyu ☰ → \"Komponentləri yoxla\" ilə sonra qura bilərsən.",
                              "Components not set up — you can do it later via menu ☰ → \"Check components\"."));
                return;
            }
            new Thread(() => SetupFix(todo)) { IsBackground = true, Name = "setup-fix" }.Start();
        }

        void SetupFix(List<string> todo)
        {
            var done = new List<string>();
            var failed = new List<string>();
            foreach (var k in todo)
            {
                if (k == "firewall")
                {
                    Post(() => SetStatus(L.T("Firewall icazəsi əlavə edilir — \"Bəli\" bas…", "Adding the Firewall rule — press \"Yes\"…"), T.Text));
                    (WinUtil.FixFirewall() ? done : failed).Add(k);
                }
                else if (k == "shortcut")
                    (WinUtil.FixShortcut() ? done : failed).Add(k);
                else failed.Add(k);
            }
            SetSetupSkip(SetupSkip().Where(k => !done.Contains(k)));
            if (failed.Count > 0)
                Post(() => SetStatus(L.T("Alınmadı: ", "Didn't work: ") + string.Join(", ", failed) +
                                     L.T(" — sonra menyu ☰ → \"Komponentləri yoxla\" ilə yenidən yoxla.", " — try again later via menu ☰ → \"Check components\"."), T.Accent));
            else
                Post(() => SetStatus(L.T("✔ Komponentlər quruldu.", "✔ Components set up."), T.Green));
        }

        // ------------------------------------------------------------ cards
        void LayoutCards()
        {
            if (grid == null) return;
            int w = grid.ClientSize.Width - grid.Padding.Horizontal;
            int c = Math.Max(1, w / T.D(230));
            if (c != cols)
            {
                cols = c;
            }
            int gap = T.D(12);
            int cw = Math.Max(T.D(160), (w - gap * (c - 1)) / c);
            int i = 0;
            int y0 = grid.AutoScrollPosition.Y;
            foreach (Control ctl in grid.Controls)
            {
                if (ctl is DeviceCard card)
                {
                    int r = i / c, col = i % c;
                    card.Bounds = new Rectangle(grid.Padding.Left + col * (cw + gap), y0 + T.D(4) + r * (card.Height + gap), cw, card.Height);
                    i++;
                }
                else
                    ctl.Location = new Point(grid.Padding.Left, y0 + T.D(10));
            }
        }

        public void RefreshCards()
        {
            if (grid == null) return;
            grid.SuspendLayout();
            foreach (Control c in grid.Controls.Cast<Control>().ToList())
            {
                grid.Controls.Remove(c);
                c.Dispose();
            }
            cards.Clear();
            var items = Store.Snapshot();
            if (statCount != null) statCount.Text = items.Count.ToString();
            if (items.Count == 0)
            {
                var l = T.Label(L.T("Hələ heç bir cihaz yoxdur.\n\nYuxarıda qarşı kompüterin ünvanını yazıb \"Qoşul\" bas,\nvə ya \"+ Telefon\" ilə telefon əlavə et.",
                                    "No devices yet.\n\nEnter the other computer's address above and press \"Connect\",\nor add a phone with \"+ Phone\"."),
                                10, false, T.Muted, T.Bg);
                grid.Controls.Add(l);
            }
            foreach (var it in items)
            {
                var card = new DeviceCard(it);
                var id = it.Id;
                ApplyStatusLook(card);
                card.MouseClick += (s, e) =>
                {
                    if (e.Button == MouseButtons.Left) ConnectItem(id);
                    else if (e.Button == MouseButtons.Right) CardMenu(id, card.PointToScreen(e.Location));
                };
                cards[id] = card;
                grid.Controls.Add(card);
            }
            grid.ResumeLayout();
            cols = 0;
            LayoutCards();
        }

        (Color, string) StatusLook(string id)
        {
            string state, reason;
            (long Pct, bool Charging)? batt;
            lock (stLk)
            {
                status.TryGetValue(id, out state);
                reasons.TryGetValue(id, out reason);
                battery.TryGetValue(id, out batt);
            }
            Color color;
            string text;
            switch (state)
            {
                case "online": color = T.Green; text = L.T("Onlayn", "Online"); break;
                case "busy": color = T.Orange; text = L.T("Məşğul", "Busy"); break;
                case "offline": color = T.Gray; text = L.T("Oflayn", "Offline"); break;
                default: color = T.Gray; text = L.T("yoxlanır…", "checking…"); break;
            }
            if (state == "offline" && Reasons.Known(reason))
                text = L.T("Oflayn — ", "Offline — ") + Reasons.Info(reason).Title + L.T("  (sağ klik → Niyə?)", "  (right-click → Why?)");
            if ((state == "online" || state == "busy") && batt != null)
                text += $"  ·  {(batt.Value.Charging ? "⚡" : "🔋")} {batt.Value.Pct}%";
            return (color, text);
        }

        void ApplyStatusLook(DeviceCard card)
        {
            var (c, t) = StatusLook(card.It.Id);
            card.DotColor = c;
            card.StatusText = t;
            card.Invalidate();
        }

        void SetItemStatus(string id, string state, string reason)
        {
            lock (stLk)
            {
                status[id] = state;
                reasons[id] = reason;
            }
            if (cards.TryGetValue(id, out var card) && !card.IsDisposed) ApplyStatusLook(card);
        }

        void CardMenu(string id, Point at)
        {
            var it = Store.Get(id);
            if (it == null) return;
            string st;
            lock (stLk) status.TryGetValue(id, out st);
            var m = MenuColors.Menu();
            m.Items.Add(MenuColors.Item(L.T("Qoşul", "Connect"), () => ConnectItem(id)));
            if (st == "offline" && it.Type == "pc") m.Items.Add(MenuColors.Item(L.T("Niyə oflayn? (yoxla)", "Why offline? (check)"), () => DiagnoseItem(id)));
            m.Items.Add(MenuColors.Item(L.T("Adını dəyiş…", "Rename…"), () => Rename(id)));
            if (it.Type == "pc") m.Items.Add(MenuColors.Item(L.T("Ünvanı dəyiş…", "Change address…"), () => ChangeAddress(id)));
            else m.Items.Add(MenuColors.Item(L.T("Telefon ayarları…", "Phone settings…"), () => OpenPhoneDialog(Store.Get(id))));
            if (!string.IsNullOrEmpty(it.Pw)) m.Items.Add(MenuColors.Item(L.T("Yadda saxlanan şifrəni sil", "Forget saved password"), () => ForgetPw(id)));
            if (it.Type == "pc")
            {
                if (it.IsPhone)
                    m.Items.Add(MenuColors.Item(L.T("🖥  Bu kompüterdir (ikonu dəyiş)", "🖥  This is a computer (change icon)"), () => SetKind(id, "windows")));
                else
                    m.Items.Add(MenuColors.Item(L.T("📱  Bu telefondur (ikonu dəyiş)", "📱  This is a phone (change icon)"), () => SetKind(id, "android")));
            }
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(MenuColors.Item(L.T("Siyahıdan sil", "Remove from list"), () => DeleteItem(id)));
            m.Closed += (s, e) => BeginInvoke(new Action(m.Dispose));
            m.Show(at);
        }

        void SetKind(string id, string os)
        {
            Store.Update(id, new JsonObject { ["os"] = os });
            RefreshCards();
        }

        (string Title, string Text) OfflineHelp(string reason, bool phone)
        {
            (string Title, string Text) r = phone && (reason == "refused" || reason == "timeout" || reason == "unreachable")
                ? Reasons.Text(reason, true) : Reasons.Info(reason);
            string extra = "";
            if (ips.Count == 0)
                extra = L.T("\n\n⚠ BU kompüterin şəbəkəsi yoxdur — bu da səbəb ola bilər.",
                            "\n\n⚠ THIS computer has no network — that could also be the reason.");
            return (r.Title, r.Text + extra);
        }

        void DiagnoseItem(string id)
        {
            var it = Store.Get(id);
            if (it == null) return;
            SetStatus($"{it.Name} " + L.T("yoxlanılır…", "checking…"), T.Text);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var pr = ClientNet.Probe(it.Host, it.Port, 4);
                string state = pr.State, reason = pr.Reason;
                Post(() =>
                {
                    SetItemStatus(id, state, reason);
                    if (state == "offline")
                    {
                        var (title, text) = OfflineHelp(reason, it.IsPhone);
                        SetStatus($"{it.Name}: {title}", T.Orange);
                        Ask.Warn(this, $"{it.Name}  ({it.Host}:{it.Port})\n\n{title}\n\n{text}");
                    }
                    else
                        SetStatus($"{it.Name} " + L.T("onlayndır — qoşula bilərsən.", "is online — you can connect."), T.Green);
                });
            });
        }

        void Rename(string id)
        {
            var it = Store.Get(id);
            if (it == null) return;
            var n = Ask.Text(this, L.T("Adını dəyiş", "Rename"), L.T("Yeni ad:", "New name:"), it.Name);
            if (!string.IsNullOrWhiteSpace(n))
            {
                Store.Update(id, new JsonObject { ["name"] = n.Trim() });
                RefreshCards();
            }
        }

        void ChangeAddress(string id)
        {
            var it = Store.Get(id);
            if (it == null) return;
            var initial = it.Host + (it.Port == AppInfo.DefaultPort ? "" : $":{it.Port}");
            var r = Ask.Address(this, L.T("Ünvanı dəyiş", "Change address"), initial);
            if (r == null) return;
            Store.Update(id, new JsonObject { ["host"] = r.Value.Host, ["port"] = r.Value.Port });
            lock (stLk) status.Remove(id);
            RefreshCards();
            pingWake.Set();
        }

        void ForgetPw(string id)
        {
            Store.Update(id, new JsonObject { ["pw"] = null });
            RefreshCards();
        }

        void DeleteItem(string id)
        {
            var it = Store.Get(id);
            if (it != null && Ask.YesNo(this, L.T($"\"{it.Name}\" siyahıdan silinsin?", $"Remove \"{it.Name}\" from the list?")))
            {
                Store.Remove(id);
                RefreshCards();
            }
        }

        void AddPc()
        {
            var r = Ask.Address(this, L.T("Kompüter əlavə et", "Add computer"));
            if (r == null) return;
            var n = Ask.Text(this, L.T("Kompüter əlavə et", "Add computer"), L.T("Ad (məsələn \"Sex kompüteri\"):", "Name (e.g. \"Workshop PC\"):"), r.Value.Host);
            Store.Add("pc", r.Value.Host, r.Value.Port, string.IsNullOrWhiteSpace(n) ? r.Value.Host : n.Trim());
            RefreshCards();
            pingWake.Set();
        }

        // ------------------------------------------------------------ live status
        void Pinger()
        {
            while (!quitting)
            {
                try
                {
                    var items = Store.Snapshot();
                    Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = 8 }, it =>
                    {
                        try { Check(it); }
                        catch (Exception ex) { Log.Error($"pinger {it.Host}: {ex.Message}"); }
                    });
                }
                catch (Exception ex) { Log.Error("pinger: " + ex.Message); }
                pingWake.WaitOne(TimeSpan.FromSeconds(PingEvery));
            }
        }

        void Check(Device it)
        {
            string state, reason = null;
            if (it.Type == "pc")
            {
                JsonObject info;
                (state, reason, info) = ClientNet.Probe(it.Host, it.Port, 2.5);
                if (info != null && !J.Bool(info, "phone") && it.Os == null)
                {
                    Store.Update(it.Id, new JsonObject { ["os"] = "windows" });
                    Post(() =>
                    {
                        if (cards.TryGetValue(it.Id, out var c)) { c.It = Store.Get(it.Id) ?? c.It; c.Invalidate(); }
                    });
                }
                if (info != null && J.Bool(info, "phone"))
                {
                    (long, bool)? batt = null;
                    if (J.IsInt(info["battery"], out long b) && b >= 0) batt = (b, J.Bool(info, "charging"));
                    lock (stLk) battery[it.Id] = batt;
                    if (it.Os != "android")
                    {
                        Store.Update(it.Id, new JsonObject { ["os"] = "android" });
                        Post(RefreshCards);
                    }
                }
            }
            else
                state = ClientNet.PortOpen(it.Host, it.Port, 2.0) ? "online" : "offline";
            var id = it.Id;
            Post(() => SetItemStatus(id, state, reason));
        }

        // ------------------------------------------------------------ this computer (host)
        void CopyIp()
        {
            if (ips.Count == 0) return;
            try
            {
                System.Windows.Forms.Clipboard.SetText(ips[0]);
                SetStatus($"{ips[0]} " + L.T("kopyalandı.", "copied."));
            }
            catch { }
        }

        void StartHost()
        {
            StopHost();
            hostError = null;
            if (Settings.HostEnabled)
            {
                try
                {
                    var h = new HostServer(Settings.ForHost, this, Settings.Port);
                    h.Start();
                    host = h;
                }
                catch (SocketException ex)
                {
                    host = null;
                    hostError = L.T($"Port {Settings.Port} açıla bilmədi — SamirBeam-ın başqa nüsxəsi (köhnə versiya) və ya başqa proqram (VNC) onu tutub. ({ex.Message})",
                                    $"Port {Settings.Port} couldn't be opened — another copy of SamirBeam (an old version) or another program (VNC) holds it. ({ex.Message})");
                    Log.Error("host start: " + ex.Message);
                }
                catch (Exception ex)
                {
                    host = null;
                    hostError = ex.Message;
                    Log.Error("host start: " + ex);
                }
            }
            UpdateHostPanel();
        }

        void StopHost()
        {
            var h = host;
            host = null;
            if (h != null)
            {
                try { h.Stop(); } catch { }
            }
        }

        void ToggleHost()
        {
            Settings.Set("host_enabled", !Settings.HostEnabled);
            StartHost();
        }

        void ChangePassword()
        {
            var pw = SetPasswordDialog.Run(this);
            if (pw == null) return;
            Settings.SetPassword(pw);
            UpdateHostPanel();
            SetStatus(L.T("Şifrə yeniləndi.", "Password updated."), T.Green);
        }

        public void UpdateHostPanel()
        {
            if (lblName == null) return;
            lblName.Text = Settings.DisplayName;
            string hint;
            if (ips.Count > 0)
            {
                lblIp.Text = ips[0];
                hint = "";
            }
            else
            {
                lblIp.Text = "—";
                hint = L.T("Şəbəkə tapılmadı.", "No network found.");
            }
            lblIpHint.Text = hint;
            lblIpHint.Visible = hint.Length > 0;

            bool on = Settings.HostEnabled;
            sw.Text = on ? L.T("AÇIQ", "ON") : L.T("BAĞLI", "OFF");
            sw.BackColor = on ? T.Green : T.Gray;
            statShare.Text = on ? L.T("Açıq", "On") : L.T("Bağlı", "Off");
            statShare.ForeColor = on ? T.Green : T.Muted;
            bool needsPw = Settings.Mode != AppInfo.ModeAsk;
            string text, ts;
            Color color;
            if (!on)
            {
                text = L.T("Heç kim bu kompüterə qoşula bilməz.", "No one can connect to this computer.");
                color = T.Muted;
                ts = "off";
            }
            else if (hostError != null)
            {
                text = hostError;
                color = T.Accent;
                ts = "off";
            }
            else if (hostSession != null)
            {
                text = "● " + hostSession + L.T(" bu kompüteri idarə edir", " is controlling this computer");
                color = T.Accent;
                ts = "active";
            }
            else if (needsPw && !Settings.HasPassword)
            {
                text = L.T("Şifrə təyin edilməyib — hələ heç kim qoşula bilməz.", "No password set — no one can connect yet.");
                color = T.Orange;
                ts = "idle";
            }
            else
            {
                text = L.T("Qoşulmaları gözləyir (port ", "Waiting for connections (port ") + Settings.Port + ").";
                color = T.Green;
                ts = "idle";
            }
            lblHost.Text = text;
            lblHost.ForeColor = color;
            lblMode.Text = L.T("Qayda: ", "Mode: ") + Fmt.ModeText(Settings.Mode);
            if (Settings.HasPassword)
            {
                pwBtn.Text = L.T("🔒  Şifrəni dəyiş", "🔒  Change password");
                pwBtn.SetKind("dark");
            }
            else
            {
                pwBtn.Text = L.T("⚠  Şifrə təyin et", "⚠  Set password");
                pwBtn.SetKind(needsPw ? "orange" : "dark");
            }
            if (pwBtn.Parent is Panel hb) LayoutHostbar(hb);
            SetTrayState(ts);
        }

        void OnHostSession(string name)
        {
            // a short drop (≤ 2.5 s) isn't shown as "left → connected again"
            bool continuing = endTimer != null;
            if (name != null)
            {
                if (endTimer != null)
                {
                    endTimer.Stop();
                    endTimer.Dispose();
                    endTimer = null;
                }
                bool same = continuing && hostSession == name && banner != null;
                hostSession = name;
                if (!same)
                {
                    CloseBanner();
                    banner = new ActiveBanner(name, KickHost, !continuing);
                    banner.Show();
                }
                if (!continuing)
                {
                    Fx.Play(Fx.INCOMING);
                    Notify($"{name} " + L.T("bu kompüterə qoşuldu.", "connected to this computer."));
                }
                UpdateHostPanel();
                return;
            }
            if (endTimer != null || hostSession == null) return;
            endTimer = new System.Windows.Forms.Timer { Interval = 2500 };
            endTimer.Tick += (s, e) =>
            {
                endTimer.Stop();
                endTimer.Dispose();
                endTimer = null;
                HostSessionGone();
            };
            endTimer.Start();
        }

        void HostSessionGone()
        {
            var active = host?.ActiveName;
            if (active != null)
            {
                hostSession = active;
                UpdateHostPanel();
                return;
            }
            hostSession = null;
            CloseBanner();
            Fx.Play(Fx.BYE);
            UpdateHostPanel();
        }

        void CloseBanner()
        {
            if (banner == null) return;
            try { banner.Close(); banner.Dispose(); } catch { }
            banner = null;
        }

        void KickHost()
        {
            CloseBanner();
            var h = host;
            if (h != null) ThreadPool.QueueUserWorkItem(_ => h.Kick());
        }

        void OpenInbox()
        {
            try
            {
                Directory.CreateDirectory(Settings.Inbox);
                WinUtil.OpenFolder(Settings.Inbox);
            }
            catch (Exception ex) { Ask.Error(this, ex.Message); }
        }

        // ---- IHostCallbacks (network threads)
        void IHostCallbacks.SessionStarted(string name, string ip) => Post(() => OnHostSession(name));
        void IHostCallbacks.SessionEnded(string name) => Post(() => OnHostSession(null));
        void IHostCallbacks.Clipboard(string text) => Post(() => OnRemoteClipboard(text, "host"));
        void IHostCallbacks.Log(string msg) { }

        void IHostCallbacks.FilesReceived(string folder, int count, List<string> errors) => Post(() =>
        {
            var text = L.T($"{count} fayl gəldi → {folder}", $"{count} files received → {folder}");
            if (errors.Count > 0) text += L.T("\nXəta: ", "\nError: ") + errors[0];
            Toast.Pop(L.T("📥 Fayl qəbul edildi", "📥 File received"), text, L.T("Qovluğu aç", "Open folder"), () => WinUtil.OpenFolder(folder));
        });

        bool IHostCallbacks.AskApproval(string name, string ip, bool canTrust, out bool trust)
        {
            var done = new ManualResetEventSlim(false);      // not disposed: a late answer must not hit a disposed event
            bool result = false, trustIt = false;
            Post(() =>
            {
                try
                {
                    var d = new ApprovalDialog(name, ip, canTrust, (ok, tr) =>
                    {
                        result = ok;
                        trustIt = tr;
                        try { done.Set(); } catch { }
                    });
                    T.Center(d);
                    d.Show();
                    Notify($"{name} " + L.T("qoşulmaq istəyir.", "wants to connect."));
                }
                catch (Exception ex)
                {
                    Log.Error("approval window: " + ex);
                    try { done.Set(); } catch { }
                }
            });
            bool answered = done.Wait(TimeSpan.FromSeconds(ApprovalDialog.Timeout + 10));
            trust = answered && result && trustIt;
            return answered && result;
        }

        void IHostCallbacks.TrustedConnected(string name) =>
            Post(() => Notify($"{name} " + L.T("etibarlı cihaz kimi qoşuldu (şifrəsiz).", "connected as a trusted device (no password).")));

        // ------------------------------------------------------------ updates (GitHub)
        /// <summary>manual = from Settings (always answers); otherwise silent unless something new was found.</summary>
        public void CheckUpdates(bool manual)
        {
            if (updating) return;
            lastUpdateCheck = Clock.Now();
            if (manual) SetStatus(L.T("Yeniləmə yoxlanılır…", "Checking for updates…"), T.Text);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var rel = Updater.Latest();
                Post(() =>
                {
                    if (rel == null)
                    {
                        if (manual)
                        {
                            SetStatus(L.T("Yeniləməni yoxlamaq olmadı.", "Couldn't check for updates."), T.Orange);
                            Ask.Warn(this, L.T("GitHub-a çatmaq olmadı və ya hələ heç bir versiya yayımlanmayıb.\nİnterneti yoxla və bir az sonra yenə yoxla.",
                                               "Couldn't reach GitHub, or no version has been published yet.\nCheck the internet and try again a bit later."));
                        }
                        return;
                    }
                    if (!Updater.IsNewer(rel.Version, AppInfo.Version))
                    {
                        if (manual)
                        {
                            SetStatus(L.T("Ən son versiyadasan", "You're on the latest version") + $" ({AppInfo.Version}).", T.Green);
                            Ask.Info(this, L.T("Ən son versiyadasan", "You're on the latest version") + $" ({AppInfo.Version}).");
                        }
                        return;
                    }
                    if (manual)
                    {
                        if (Ask.YesNo(this, L.T($"Yeni versiya var: {rel.Version}\nSənin versiyan: {AppInfo.Version}\n\nİndi yeniləyim? (Proqram bağlanıb yeni versiya ilə özü açılacaq, ayarlar və cihazlar qalır.)",
                                                $"A new version is available: {rel.Version}\nYour version: {AppInfo.Version}\n\nUpdate now? (The app closes and reopens as the new version; settings and devices are kept.)")))
                            InstallUpdate(rel);
                        return;
                    }
                    if (Settings.Bool("auto_update", true))
                    {
                        pendingUpdate = rel;
                        TryAutoInstall();
                    }
                    else
                        Toast.Pop(L.T("⬆ Yeni versiya: ", "⬆ New version: ") + rel.Version,
                                  L.T("SamirBeam-un yeni versiyası çıxıb.", "A new version of SamirBeam is out."),
                                  L.T("Yenilə", "Update"), () => InstallUpdate(rel), 20);
                });
            });
        }

        /// <summary>Automatic update — only while no one is connected (here or to this computer).</summary>
        void TryAutoInstall()
        {
            var rel = pendingUpdate;
            if (rel == null || updating) return;
            if (hostSession != null || viewers.Any(v => !v.Closed) || host?.ActiveName != null) return;     // a session is running — later
            pendingUpdate = null;
            Notify(L.T("Yeni versiya yüklənir: ", "Downloading the new version: ") + rel.Version);
            InstallUpdate(rel);
        }

        void InstallUpdate(Updater.Release rel)
        {
            if (updating) return;
            updating = true;
            SetStatus(L.T("Yeni versiya endirilir…", "Downloading the new version…"), T.Text);
            new Thread(() =>
            {
                try
                {
                    int lastPct = -1;
                    var path = Updater.Download(rel, (got, total) =>
                    {
                        if (total <= 0) return;
                        int pct = (int)(got * 100 / total);
                        if (pct == lastPct) return;
                        lastPct = pct;
                        Post(() => SetStatus(L.T("Yeni versiya endirilir… ", "Downloading the new version… ") + $"{rel.Version}  {pct}%", T.Text));
                    });
                    Post(() => SetStatus(L.T("Quraşdırılır — proqram bir neçə saniyəyə yenidən açılacaq…", "Installing — the app reopens in a few seconds…"), T.Green));
                    bool started = Updater.RunSetup(path);           // may wait for the UAC answer — not on the UI thread
                    Post(() =>
                    {
                        if (started)
                        {
                            var t = new System.Windows.Forms.Timer { Interval = 800 };
                            t.Tick += (s, e) =>
                            {
                                t.Stop();
                                Quit();
                            };
                            t.Start();
                        }
                        else
                        {
                            updating = false;
                            SetStatus(L.T("Yeniləmə ləğv edildi (Windows icazə vermədi).", "Update cancelled (Windows didn't allow it)."), T.Orange);
                        }
                    });
                }
                catch (Exception ex)
                {
                    var m = ex.Message;
                    Log.Error("update: " + m);
                    Post(() =>
                    {
                        updating = false;
                        SetStatus(L.T("Yeniləmə alınmadı: ", "Update failed: ") + m, T.Accent);
                    });
                }
            }) { IsBackground = true, Name = "update" }.Start();
        }

        // ------------------------------------------------------------ Administrator mode
        public bool AdminModeEnabled()
        {
            if (adminMode == null) adminMode = WinUtil.AdminModeEnabled();
            return adminMode.Value;
        }

        void ApplyUacMode()
        {
            try
            {
                if (Elevation.IsAdmin && Settings.Bool("uac_remote", true) && WinUtil.UacSecureDesktop() && AdminModeEnabled())
                    if (WinUtil.SetUacSecureDesktop(false)) Log.Error("UAC prompt moved to the normal desktop (Administrator mode)");
                // the SYSTEM helper that makes UAC "Yes/No" clickable remotely (Helper.cs) — off the UI thread
                if (Elevation.IsAdmin && AdminModeEnabled())
                    new Thread(() =>
                    {
                        try { WinUtil.EnsureHelperService(); }
                        catch (Exception ex) { Log.Error("service: " + ex.Message); }
                    }) { IsBackground = true, Name = "svc" }.Start();
            }
            catch (Exception ex) { Log.Error("uac mode: " + ex.Message); }
        }

        public void SetAdminMode(bool on)
        {
            if (on && !Ask.YesNo(this, L.T(
                    "Administrator rejimi:\n\n" +
                    "• Task Manager, quraşdırıcılar və digər admin pəncərələri uzaqdan idarə olunacaq.\n" +
                    "• SamirBeam Windows açılanda admin kimi özü başlayacaq.\n" +
                    "• UAC \"Bəli/Xeyr\" pəncərəsi adi ekranda çıxacaq ki, uzaqdan görünsün və basılsın\n" +
                    "• Kiçik \"SamirBeam\" xidməti (SYSTEM) quraşdırılır — UAC \"Bəli/Xeyr\" düymələri məhz onun sayəsində\n" +
                    "  telefondan və digər kompüterdən basılır (Windows adi proqramın klikini orada bloklayır).\n" +
                    "  (Windows-un \"təhlükəsiz masaüstü\" söndürülür; rejimi söndürəndə geri qaytarılır).\n" +
                    "• İndi UAC bir dəfə \"Bəli\" soruşacaq, sonra proqram admin kimi yenidən açılacaq.\n\nDavam edim?",
                    "Administrator mode:\n\n" +
                    "• Task Manager, installers and other admin windows can be controlled remotely.\n" +
                    "• SamirBeam will start as admin with Windows.\n" +
                    "• The UAC \"Yes/No\" prompt will appear on the normal screen so it can be seen and clicked remotely\n" +
                    "• A small \"SamirBeam\" service (SYSTEM) is installed — it is what lets the UAC \"Yes/No\" buttons\n" +
                    "  be clicked from the phone and other computers (Windows blocks a normal program's clicks there).\n" +
                    "  (Windows' \"secure desktop\" is turned off; turned back on when you disable this mode).\n" +
                    "• UAC will ask \"Yes\" once now, then the app restarts as admin.\n\nContinue?")))
                return;
            if (!WinUtil.SetAdminMode(on))
            {
                Ask.Error(this, L.T("Alınmadı (UAC-da \"Xeyr\" basıldı və ya Windows icazə vermədi).", "Failed (\"No\" was pressed in UAC or Windows refused)."));
                return;
            }
            adminMode = on;
            Settings.Set("uac_remote", on);
            if (!on && !WinUtil.UacSecureDesktop()) WinUtil.SetUacSecureDesktop(true);
            if (on)
            {
                if (WinUtil.RestartAsAdmin())
                {
                    SetStatus(L.T("Admin kimi yenidən açılır…", "Restarting as admin…"), T.Green);
                    var t = new System.Windows.Forms.Timer { Interval = 300 };
                    t.Tick += (s, e) =>
                    {
                        t.Stop();
                        Quit();
                    };
                    t.Start();
                }
            }
            else
            {
                try { Autostart.Set(true); } catch { }
                Ask.Info(this, L.T("Administrator rejimi söndürüldü. Proqramı bağlayıb yenidən aç.", "Administrator mode turned off. Close and reopen the app."));
            }
        }

        public void ApplySettings(string name, string mode, int port, string inbox, bool trayOnClose, bool clipboard, bool autostart)
        {
            bool restart = port != Settings.Port;
            Settings.Set("name", name);
            Settings.Set("mode", mode);
            Settings.Set("port", port);
            Settings.Set("inbox", inbox);
            Settings.Set("tray_on_close", trayOnClose);
            Settings.Set("clipboard", clipboard);
            try
            {
                if (!AdminModeEnabled() && autostart != Autostart.Get()) Autostart.Set(autostart);
            }
            catch (Exception ex)
            {
                Ask.Error(this, L.T("Avtomatik başlama ayarlanmadı:\n", "Couldn't set up autostart:\n") + ex.Message);
            }
            if (restart || hostError != null) StartHost();
            UpdateHostPanel();
            SetStatus(L.T("Ayarlar yadda saxlandı.", "Settings saved."), T.Green);
        }

        // ------------------------------------------------------------ clipboard
        public void SyncClipboardNow()
        {
            if (!Settings.Clipboard) return;
            string text = null;
            for (int i = 0; i < 3 && text == null; i++)
            {
                try
                {
                    if (!System.Windows.Forms.Clipboard.ContainsText()) return;
                    text = System.Windows.Forms.Clipboard.GetText();
                }
                catch (ExternalException)
                {
                    Thread.Sleep(30);                 // another program holds the clipboard for a moment
                }
                catch { return; }
            }
            if (string.IsNullOrEmpty(text) || text == lastClip) return;
            lastClip = text;
            if (System.Text.Encoding.UTF8.GetByteCount(text) <= AppInfo.ClipboardMax) BroadcastClip(text, null);
        }

        void BroadcastClip(string text, object source)
        {
            foreach (var v in viewers.ToList())
                if (!ReferenceEquals(v, source) && v.Alive)
                {
                    var s = v.Sess;
                    ThreadPool.QueueUserWorkItem(_ => s.SendClipboard(text));
                }
            var h = host;
            if (!"host".Equals(source) && h != null && h.ActiveName != null) ThreadPool.QueueUserWorkItem(_ => h.PushClipboard(text));
        }

        public void OnRemoteClipboard(string text, object source)
        {
            if (!Settings.Clipboard || string.IsNullOrEmpty(text) || text == lastClip) return;
            lastClip = text;
            try { System.Windows.Forms.Clipboard.SetText(text); }
            catch (Exception ex)
            {
                Log.Error("clipboard set: " + ex.Message);
                return;
            }
            BroadcastClip(text, source);
        }

        // ------------------------------------------------------------ connecting to a computer
        void ConnectFromBar()
        {
            var text = addr.Text.Trim();
            if (text.Length == 0)
            {
                addr.Focus();
                return;
            }
            (string Host, int Port) a;
            try { a = Fmt.ParseAddress(text); }
            catch (FormatException)
            {
                Ask.Error(this, L.T("Ünvan düzgün deyil. Məsələn: 192.168.1.20", "The address is invalid. Example: 192.168.1.20"));
                return;
            }
            ConnectPc(a.Host, a.Port, Store.Find("pc", a.Host, a.Port));
        }

        void ConnectItem(string id)
        {
            var it = Store.Get(id);
            if (it == null) return;
            if (it.Type == "phone") ConnectPhone(it);
            else ConnectPc(it.Host, it.Port, it);
        }

        void ConnectPc(string host, int port, Device item)
        {
            if (connecting)
            {
                SetStatus(L.T("Başqa qoşulma davam edir…", "Another connection is in progress…"), T.Orange);
                return;
            }
            foreach (var v in viewers)
            {
                if (!v.Closed && item != null && v.Item?.Id == item.Id)
                {
                    if (v.WindowState == FormWindowState.Minimized) v.WindowState = FormWindowState.Normal;
                    v.Activate();
                    return;
                }
            }
            connecting = true;
            var label = item?.Name ?? host;
            var saved = item != null && !string.IsNullOrEmpty(item.Pw) ? DeviceStore.UnprotectText(item.Pw) : null;
            SetStatus($"{label} — " + L.T("qoşulur…", "connecting…"), T.Text);
            new Thread(() => ConnectWorker(host, port, item, saved, label)) { IsBackground = true, Name = "connect" }.Start();
        }

        void ConnectWorker(string host, int port, Device item, string saved, string label)
        {
            string pw = null;
            bool? remember = null;
            string error = null;
            int attempt = 0;
            bool trustFirst = item?.Trusted ?? false;       // that side trusts this computer → no password window
            while (true)
            {
                attempt++;
                var bridge = new Bridge(this);
                var sess = new ClientSession(host, port, bridge, Settings.Bool("use_tls", true)) { TrustFirst = trustFirst };
                bridge.Sess = sess;
                int at = attempt;
                try
                {
                    sess.Open(hello =>
                    {
                        if (saved != null && at == 1)
                        {
                            pw = saved;
                            return saved;
                        }
                        bool canTrust = J.Bool(hello, "trust") && !string.IsNullOrEmpty(J.Str(hello, "hid", null));
                        var r = AskBlocking(() =>
                        {
                            using var d = new PasswordDialog(label, error, canTrust);
                            T.Center(d, this);
                            return d.ShowDialog(Visible ? this : null) == DialogResult.OK ? (d.Password, d.Remember, d.Trust) : ((string, bool, bool)?)null;
                        });
                        if (r == null) return null;
                        pw = r.Value.Item1;
                        remember = r.Value.Item2;
                        sess.TrustRequest = r.Value.Item3;
                        return pw;
                    }, Settings.DisplayName, () => Post(() => SetStatus($"{label}: " + L.T("qarşı tərəfin \"İcazə ver\" basması gözlənilir…",
                                                                                         "waiting for the other side to press \"Allow\"…"), T.Orange)));
                }
                catch (CancelledException)
                {
                    Post(() => ConnectEnd(L.T("Ləğv edildi.", "Cancelled.")));
                    return;
                }
                catch (ConnectError ex)
                {
                    if (ex.Code == "trust_revoked" && trustFirst)
                    {
                        // that side doesn't trust this computer any more → forget it and ask the password
                        trustFirst = false;
                        if (item != null)
                        {
                            Store.Update(item.Id, new JsonObject { ["trusted"] = false });
                            item = Store.Get(item.Id) ?? item;
                        }
                        error = L.T("Bu cihaz artıq etibarlı deyil — şifrəni yaz.", "This device is no longer trusted — type the password.");
                        attempt--;                            // not a wrong password
                        continue;
                    }
                    if (ex.Code == "bad_pw" && attempt < 5)
                    {
                        if (saved != null && attempt == 1 && item != null)
                        {
                            Store.Update(item.Id, new JsonObject { ["pw"] = null });          // the saved password is outdated
                            Post(RefreshCards);
                        }
                        error = L.T("Şifrə səhvdir, yenidən yaz.", "Wrong password, type it again.");
                        continue;
                    }
                    var m = ex.Message;
                    Post(() => ConnectFailed(label, m));
                    return;
                }
                catch (Exception ex)
                {
                    var key = Reasons.ErrorKey(ex);
                    if (key == "other" && !(ex is IOException) && !(ex is SocketException))
                    {
                        var m = ex.Message;
                        Post(() => ConnectFailed(label, m));
                        return;
                    }
                    var (_, reason, _) = ClientNet.Probe(host, port, 4);
                    bool isPh = item?.IsPhone ?? false;
                    var (title, text) = OfflineHelp(reason ?? "timeout", isPh);
                    var lead = isPh ? L.T("Telefona çatmaq olmadı: ", "Couldn't reach the phone: ") : L.T("Kompüterə çatmaq olmadı: ", "Couldn't reach the computer: ");
                    Post(() => ConnectFailed(label, lead + $"{title}\n\n{text}"));
                    return;
                }
                var finalPw = pw;
                var finalRemember = remember;
                Post(() => ConnectOk(host, port, item, sess, bridge, finalPw, finalRemember));
                return;
            }
        }

        void ConnectEnd(string msg)
        {
            connecting = false;
            SetStatus(msg);
        }

        void ConnectFailed(string label, string msg)
        {
            connecting = false;
            SetStatus($"{label}: " + L.T("qoşulmaq alınmadı", "connection failed"), T.Accent);
            Ask.Error(this, $"{label}\n\n{msg}");
        }

        void ConnectOk(string host, int port, Device item, ClientSession sess, Bridge bridge, string pw, bool? remember)
        {
            connecting = false;
            if (item == null || Store.Get(item.Id) == null)
            {
                var name = J.Str(sess.Hello, "name", null);
                item = Store.Add("pc", host, port, string.IsNullOrEmpty(name) ? host : name);
            }
            item = Store.Touch(item.Id, pw, remember) ?? item;
            if (item.Trusted != sess.Trusted) item = Store.Update(item.Id, new JsonObject { ["trusted"] = sess.Trusted }) ?? item;
            if (sess.IsPhone && item.Os != "android") item = Store.Update(item.Id, new JsonObject { ["os"] = "android" }) ?? item;
            else if (!sess.IsPhone && item.Os == null) item = Store.Update(item.Id, new JsonObject { ["os"] = "windows" }) ?? item;
            SetStatus(L.T("Qoşuldu: ", "Connected: ") + item.Name, T.Green);
            addr.Text = "";
            var v = new ViewerForm(this, sess, bridge, item);
            viewers.Add(v);
            v.Show();
            RefreshCards();
        }

        public void ViewerClosed(ViewerForm v)
        {
            viewers.Remove(v);
            reconnecting.Remove(v);
            pingWake.Set();
        }

        // ------------------------------------------------------------ automatic reconnect
        /// <summary>Silently reconnects a viewer whose network dropped. True = attempt started.</summary>
        public bool BeginAutoReconnect(ViewerForm v)
        {
            if (v.Closed || reconnecting.Contains(v)) return reconnecting.Contains(v);
            string host = v.Sess.Host;
            int port = v.Sess.Port;
            string saved = null;
            if (v.Item != null && !string.IsNullOrEmpty(v.Item.Pw)) saved = DeviceStore.UnprotectText(v.Item.Pw);
            saved ??= v.Sess.LastPw;                  // typed in this session (memory only)
            reconnecting.Add(v);
            new Thread(() =>
            {
                try { ReconnectWorker(host, port, v.Item, saved, v); }
                catch (Exception ex)
                {
                    Log.Error("reconnect: " + ex.Message);
                    Post(() =>
                    {
                        reconnecting.Remove(v);
                        v.ReconnectFailed(null);
                    });
                }
            }) { IsBackground = true, Name = "reconnect" }.Start();
            return true;
        }

        void ReconnectWorker(string host, int port, Device item, string saved, ViewerForm v)
        {
            const int MaxTries = 15;
            int tries = 0;
            string lastKey = null;
            bool trustFirst = (item?.Trusted ?? false) || v.Sess.Trusted;
            var stopCodes = new HashSet<string> { "bad_pw", "old_client", "locked", "rejected", "no_pw", "tls_required", "blocked", "trust_revoked" };
            while (tries < MaxTries)
            {
                if (v.Closed) return;
                tries++;
                var bridge = new Bridge(this);
                var sess = new ClientSession(host, port, bridge, Settings.Bool("use_tls", true)) { TrustFirst = trustFirst };
                bridge.Sess = sess;
                try
                {
                    sess.Open(hello => saved, Settings.DisplayName);
                }
                catch (ConnectError ce) when (ce.Code == "trust_revoked" && trustFirst)
                {
                    trustFirst = false;                   // no longer trusted there
                    if (item != null) Store.Update(item.Id, new JsonObject { ["trusted"] = false });
                    if (saved != null) continue;          // try the password right away
                    lastKey = "password";
                    break;
                }
                catch (CancelledException)
                {
                    lastKey = "password";             // a password is needed and none is saved
                    break;
                }
                catch (Exception ex)
                {
                    lastKey = Reasons.ErrorKey(ex);
                    int n = tries;
                    var k = lastKey;
                    Post(() => v.RetryStatus(n, MaxTries, k));
                    if (ex is ConnectError ce && stopCodes.Contains(ce.Code)) break;
                    Thread.Sleep(Math.Min(5, 1 + tries) * 1000);
                    continue;
                }
                Post(() =>
                {
                    reconnecting.Remove(v);
                    if (v.Closed || v.IsDisposed)
                    {
                        sess.Close();
                        return;
                    }
                    Device it = item;
                    if (it != null && Store.Get(it.Id) != null)
                    {
                        it = Store.Touch(it.Id) ?? it;
                        if (it.Trusted != sess.Trusted) it = Store.Update(it.Id, new JsonObject { ["trusted"] = sess.Trusted }) ?? it;
                        if (sess.IsPhone && it.Os != "android") it = Store.Update(it.Id, new JsonObject { ["os"] = "android" }) ?? it;
                    }
                    SetStatus(L.T("Yenidən qoşuldu: ", "Reconnected: ") + v.DevName, T.Green);
                    v.Attach(sess, bridge, it);
                    RefreshCards();
                });
                return;
            }
            var key = lastKey;
            Post(() =>
            {
                reconnecting.Remove(v);
                v.ReconnectFailed(key);
            });
        }

        // ------------------------------------------------------------ phone (adb + scrcpy)
        void EnsurePhoneTools(Action<string, string> then)
        {
            var (scrcpy, adb) = PhoneTools.Find(Settings.Str("scrcpy_dir", ""));
            if (scrcpy != null)
            {
                then(scrcpy, adb);
                return;
            }
            if (!Ask.YesNo(this, L.T("Telefon üçün scrcpy proqramı lazımdır (pulsuz, ~10 MB, github.com).\nİndi avtomatik endirilsin?",
                                     "The phone needs the scrcpy program (free, ~10 MB, github.com).\nDownload it automatically now?")))
                return;
            SetStatus(L.T("scrcpy endirilir…", "downloading scrcpy…"), T.Text);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var (s, a) = PhoneTools.DownloadScrcpy((got, total) =>
                        Post(() => SetStatus(L.T("scrcpy endirilir… ", "downloading scrcpy… ") + $"{got * 100 / Math.Max(total, 1)}%", T.Text)));
                    if (s == null) throw new Exception(L.T("endirildi, amma scrcpy.exe tapılmadı", "downloaded, but scrcpy.exe wasn't found"));
                    Post(() =>
                    {
                        SetStatus(L.T("scrcpy hazırdır.", "scrcpy is ready."), T.Green);
                        then(s, a);
                    });
                }
                catch (Exception ex)
                {
                    var m = ex.Message;
                    Post(() =>
                    {
                        SetStatus(L.T("scrcpy endirilmədi", "scrcpy wasn't downloaded"), T.Accent);
                        Ask.Error(this, L.T($"scrcpy endirilmədi:\n{m}\n\nƏl ilə: github.com/Genymobile/scrcpy/releases səhifəsindən win64 zip-i endir və {PhoneTools.ScrcpyHome} qovluğuna aç.",
                                            $"scrcpy wasn't downloaded:\n{m}\n\nManually: download the win64 zip from github.com/Genymobile/scrcpy/releases and extract it to {PhoneTools.ScrcpyHome}."));
                    });
                }
            });
        }

        public void PhonePair(string ip, int pairPort, string code, Action<bool, string> cb)
        {
            EnsurePhoneTools((scrcpy, adb) => ThreadPool.QueueUserWorkItem(_ =>
            {
                var (ok, outp) = PhoneTools.Pair(adb, ip, pairPort, code);
                Post(() => cb(ok, outp));
            }));
        }

        void ConnectPhone(Device it)
        {
            EnsurePhoneTools((scrcpy, adb) =>
            {
                SetStatus($"{it.Name} — " + L.T("telefona qoşulur…", "connecting to the phone…"), T.Text);
                new Thread(() =>
                {
                    try
                    {
                        var (ok, outp, serial) = PhoneTools.Connect(adb, it.Host, it.Port);
                        if (!ok)
                        {
                            Post(() => PhoneFailed(it.Name, outp));
                            return;
                        }
                        using var proc = PhoneTools.LaunchScrcpy(scrcpy, adb, serial, it.Name, it.Audio);
                        Store.Touch(it.Id);
                        Post(() =>
                        {
                            RefreshCards();
                            SetStatus($"{it.Name} " + L.T("açıldı.", "opened."), T.Green);
                        });
                        var lines = new List<string>();
                        void Collect(string line)
                        {
                            if (line == null) return;
                            lock (lines)
                            {
                                lines.Add(line.TrimEnd());
                                if (lines.Count > 15) lines.RemoveAt(0);
                            }
                        }
                        proc.OutputDataReceived += (s, e) => Collect(e.Data);
                        proc.ErrorDataReceived += (s, e) => Collect(e.Data);
                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();
                        proc.WaitForExit();
                        if (proc.ExitCode != 0)
                        {
                            string tail;
                            lock (lines) tail = string.Join("\n", lines.Skip(Math.Max(0, lines.Count - 8)));
                            Post(() => PhoneFailed(it.Name, tail));
                        }
                    }
                    catch (Exception ex)
                    {
                        var m = ex.Message;
                        Post(() => PhoneFailed(it.Name, m));
                    }
                }) { IsBackground = true, Name = "phone" }.Start();
            });
        }

        void PhoneFailed(string name, string outp)
        {
            SetStatus($"{name}: " + L.T("telefona qoşulmaq alınmadı", "couldn't connect to the phone"), T.Accent);
            outp ??= "";
            Ask.Error(this, $"{name}\n\n" + L.T(
                "Telefona qoşulmaq alınmadı.\n\nYoxla:\n• Telefon və bu kompüter eyni Wi-Fi-dadır?\n" +
                "• Wireless debugging açıqdır? (Telefon yenidən başlayanda port dəyişir —\n  kartda sağ klik → Telefon ayarları ilə yeni portu yaz.)\n" +
                "• İlk dəfədirsə, əvvəl cütləşdir (pair).\n\nƏtraflı: ",
                "Couldn't connect to the phone.\n\nCheck:\n• Are the phone and this computer on the same Wi-Fi?\n" +
                "• Is Wireless debugging on? (The port changes when the phone restarts —\n  right-click the card → Phone settings and enter the new port.)\n" +
                "• If it's the first time, pair first.\n\nDetails: ") + (outp.Length > 600 ? outp.Substring(outp.Length - 600) : outp));
        }

        // ------------------------------------------------------------ window / exit
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!quitting && e.CloseReason == CloseReason.UserClosing && Settings.TrayOnClose)
            {
                e.Cancel = true;
                Hide();
                if (!Settings.Bool("tray_hint_shown", false))
                {
                    Settings.Set("tray_hint_shown", true);
                    Toast.Pop(AppInfo.Name, L.T("Proqram saatın yanında işləməyə davam edir. Tam bağlamaq üçün ikona sağ klik → Çıxış.",
                                                "The program keeps running next to the clock. To quit completely right-click the icon → Exit."));
                }
                return;
            }
            if (!quitting)
            {
                quitting = true;
                Cleanup();
            }
            base.OnFormClosing(e);
        }

        void Cleanup()
        {
            allowShow = true;
            pingWake.Set();
            foreach (var v in viewers.ToList())
            {
                try { v.Close(); } catch { }
            }
            CloseBanner();
            StopHost();
            try { tray.Visible = false; } catch { }
        }

        public void Quit()
        {
            if (quitting) return;
            quitting = true;
            Cleanup();
            Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ipTimer?.Dispose();
                updateTimer?.Dispose();
                tray.Dispose();
                trayMenu.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
