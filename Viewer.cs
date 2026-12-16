// Remote screen window (PC → PC and PC → phone), file transfer rows and the remote file browser — ui_viewer.py.
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace SamirBeam
{
    /// <summary>Between the network thread and the viewer window: pastes JPEG patches onto the full picture
    /// (even before the window exists), forwards everything else.</summary>
    sealed class Bridge : IClientHandlers
    {
        readonly MainForm app;
        public readonly object Lk = new object();
        public Bitmap Full;                         // 32bppPArgb — fastest to draw
        public volatile ViewerForm Viewer;
        public ClientSession Sess;
        public int Frames;                          // frames received (for the title's fps)

        public Bridge(MainForm app) { this.app = app; }

        public void Frame(int fw, int fh, List<(int X, int Y, byte[] Jpeg)> patches)
        {
            if (fw <= 0 || fh <= 0) return;
            var decoded = new List<(int X, int Y, Image Img, MemoryStream Ms)>(patches.Count);
            try
            {
                foreach (var (x, y, jpg) in patches)
                {
                    var ms = new MemoryStream(jpg);
                    decoded.Add((x, y, Image.FromStream(ms, false, false), ms));       // GDI+ needs the stream while drawing
                }
                lock (Lk)
                {
                    if (Full == null || Full.Width != fw || Full.Height != fh)
                    {
                        Full?.Dispose();
                        Full = new Bitmap(fw, fh, PixelFormat.Format32bppPArgb);
                        using var g0 = Graphics.FromImage(Full);
                        g0.Clear(Color.Black);
                    }
                    using var g = Graphics.FromImage(Full);
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    foreach (var d in decoded) g.DrawImage(d.Img, d.X, d.Y, d.Img.Width, d.Img.Height);
                    Frames++;
                }
            }
            catch (Exception ex)
            {
                Log.Error("frame decode: " + ex.Message);
            }
            finally
            {
                foreach (var d in decoded)
                {
                    d.Img.Dispose();
                    d.Ms.Dispose();
                }
            }
            Viewer?.OnFrame(this);
        }

        public void Stats(JsonObject data) => Viewer?.Post(v => v.OnStats(this, data));
        public void Resized(JsonObject info)
        {
            var copy = (JsonObject)info.DeepClone();
            Viewer?.Post(v => v.OnResized(this, copy));
        }
        public void Clipboard(string text) => app.Post(() => app.OnRemoteClipboard(text, Viewer));
        public void Listing(JsonObject data) => Viewer?.Post(v => v.OnListing(this, data));
        public void Audio(byte[] pkt) => Viewer?.OnAudio(this, pkt);
        public void Closed() => Viewer?.Post(v => v.OnClosed(this));
    }

    /// <summary>The picture surface: receives raw keys (Alt, F10, Tab, arrows go to the remote, not to the menu).</summary>
    sealed class ScreenView : Control
    {
        public Action<bool, int, long> RawKey;

        public ScreenView()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                     ControlStyles.Selectable | ControlStyles.ResizeRedraw, true);
            TabStop = true;
            BackColor = Color.Black;
        }

        const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101, WM_CHAR = 0x102, WM_DEADCHAR = 0x103,
                  WM_SYSKEYDOWN = 0x104, WM_SYSKEYUP = 0x105, WM_SYSCHAR = 0x106, WM_SYSDEADCHAR = 0x107;

        public override bool PreProcessMessage(ref Message msg)
        {
            if (msg.Msg >= WM_KEYDOWN && msg.Msg <= WM_SYSDEADCHAR) return false;    // no menu / dialog key handling
            return base.PreProcessMessage(ref msg);
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_KEYDOWN:
                case WM_SYSKEYDOWN:
                    RawKey?.Invoke(true, (int)(long)m.WParam, (long)m.LParam);
                    return;
                case WM_KEYUP:
                case WM_SYSKEYUP:
                    RawKey?.Invoke(false, (int)(long)m.WParam, (long)m.LParam);
                    return;
                case WM_CHAR:
                case WM_DEADCHAR:
                case WM_SYSCHAR:
                case WM_SYSDEADCHAR:
                    return;
            }
            base.WndProc(ref m);
        }

        protected override bool IsInputKey(Keys keyData) => true;
    }

    /// <summary>Thin progress line in the accent color.</summary>
    sealed class ProgressLine : Control
    {
        double value;

        public ProgressLine()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            BackColor = T.Card;
        }

        public double Value
        {
            get => value;
            set
            {
                this.value = Math.Max(0, Math.Min(100, value));
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(T.Card);
            int w = (int)(Width * value / 100.0);
            using var b = new SolidBrush(T.Accent);
            e.Graphics.FillRectangle(b, 0, 0, w, Height);
        }
    }

    sealed class TransferRow
    {
        readonly ViewerForm viewer;
        public readonly Transfer Tr;
        readonly string title;
        public readonly FlowLayoutPanel Frame;
        readonly Label lbl;
        readonly ProgressLine bar;
        readonly FlatButton btn;

        public TransferRow(ViewerForm viewer, Transfer tr, string title)
        {
            this.viewer = viewer;
            Tr = tr;
            this.title = title;
            Frame = T.Row(T.Panel);
            Frame.Margin = new Padding(T.D(8), T.D(3), T.D(8), T.D(3));
            lbl = T.Label(title, 9);
            lbl.AutoSize = false;
            lbl.Size = new Size(T.D(460), T.D(20));
            lbl.TextAlign = ContentAlignment.MiddleLeft;
            lbl.AutoEllipsis = true;
            Frame.Controls.Add(lbl);
            bar = new ProgressLine { Size = new Size(T.D(220), T.D(8)), Margin = new Padding(T.D(8), T.D(6), T.D(8), 0) };
            Frame.Controls.Add(bar);
            btn = T.Button(L.T("Ləğv et", "Cancel"), Cancel, "dark", 8, true, 8, 2);
            Frame.Controls.Add(btn);
            viewer.AddTransferRow(this);
        }

        void Cancel()
        {
            viewer.Sess.Cancel(Tr);
            lbl.Text = $"{title} — " + L.T("ləğv edilir…", "cancelling…");
        }

        public void Update()
        {
            if (Frame.IsDisposed) return;
            string files = Tr.Count > 1 ? $"{Tr.Count} " + L.T("fayl", "files") + ", " : "";
            string cur = !string.IsNullOrEmpty(Tr.Current) && Tr.Count > 1 ? $" — {Tr.Current}" : "";
            lbl.Text = $"{title}: {files}{Fmt.Size(Tr.Done)} / {Fmt.Size(Tr.Total)} ({Tr.Percent:0}%){cur}";
            bar.Value = Tr.Percent;
        }

        public void Done()
        {
            if (Frame.IsDisposed) return;
            btn.Visible = false;
            string text;
            Color color;
            string err0;
            lock (Tr.Errors) err0 = Tr.Errors.Count > 0 ? Tr.Errors[0] : null;
            if (Tr.Cancelled)
            {
                text = $"{title}: " + L.T("ləğv edildi", "cancelled");
                color = T.Muted;
            }
            else if (err0 != null)
            {
                text = $"{title}: {Tr.OkCount} " + L.T("fayl alındı, xəta: ", "files received, error: ") + err0;
                color = T.Accent;
            }
            else
            {
                var where = Tr.Kind == "up" ? L.T("qarşı kompüterdə: ", "on the other computer: ") + (Tr.Folder ?? "") : "";
                text = $"{title}: ✔ {Tr.OkCount} " + L.T("fayl hazırdır", "files ready") + $"  {where}";
                color = T.Green;
            }
            lbl.Text = text;
            lbl.ForeColor = color;
            if (err0 == null && !Tr.Cancelled) bar.Value = 100;
            if (Tr.Kind == "down" && Tr.OkCount > 0 && Tr.Folder != null)
            {
                var folder = Tr.Folder;
                Frame.Controls.Add(T.Button(L.T("Qovluğu aç", "Open folder"), () => WinUtil.OpenFolder(folder), "dark", 8, true, 8, 2));
            }
            var t = new System.Windows.Forms.Timer { Interval = err0 == null ? 8000 : 20000 };
            t.Tick += (s, e) =>
            {
                t.Stop();
                t.Dispose();
                viewer.RemoveTransferRow(this);
            };
            t.Start();
        }
    }

    sealed class ViewerForm : Form
    {
        static readonly (string Key, string Az, string En)[] QualityLabels =
        {
            ("auto", "Avtomatik (tövsiyə olunur)", "Automatic (recommended)"),
            ("low", "Aşağı (zəif internet)", "Low (weak internet)"),
            ("medium", "Orta", "Medium"),
            ("high", "Yüksək", "High"),
            ("max", "Maksimum", "Maximum"),
        };
        static readonly (string Az, string En, string Act)[] PhoneBar =
        {
            ("◀ Geri", "◀ Back", "back"), ("⬤ Ana ekran", "⬤ Home", "home"), ("▢ Son tətbiqlər", "▢ Recents", "recents"),
            ("🔔", "🔔", "notifications"), ("⚙ Wi-Fi", "⚙ Wi-Fi", "quick_settings"), ("🔉", "🔉", "vol_down"), ("🔊", "🔊", "vol_up"),
            ("🔒 Kilidlə", "🔒 Lock", "lock"),
        };
        static readonly (string Az, string En, string Act)[] PhoneKeys =
        {
            ("◀ Geri", "◀ Back", "back"), ("⬤ Ana ekran", "⬤ Home", "home"), ("▢ Son tətbiqlər", "▢ Recents", "recents"),
            ("🔔 Bildirişlər", "🔔 Notifications", "notifications"), ("⚙ Sürətli ayarlar", "⚙ Quick settings", "quick_settings"),
            ("🔊 Səs +", "🔊 Volume +", "vol_up"), ("🔉 Səs −", "🔉 Volume −", "vol_down"), ("🔇 Səssiz", "🔇 Mute", "mute"),
            ("🔒 Ekranı kilidlə", "🔒 Lock screen", "lock"), ("💡 Ekranı yandır", "💡 Wake screen", "wake"),
            ("📸 Ekran şəkli", "📸 Screenshot", "screenshot"), ("⏻ Söndür menyusu", "⏻ Power menu", "power"),
        };

        readonly MainForm app;
        public ClientSession Sess;
        Bridge bridge;
        public Device Item;
        public readonly string DevName;
        public bool Closed;
        public bool Alive => Sess != null && Sess.Alive && !Closed;
        public bool IsPhone;
        (int W, int H) remoteSize;
        readonly ScreenView view;
        readonly MenuStrip menu;
        readonly FlowLayoutPanel tbar;
        Panel phoneBar;
        TableLayoutPanel phoneGrid;
        Label battLbl;
        FlatButton soundBtn;
        readonly List<FlatButton> phoneBtns = new List<FlatButton>();
        int phoneCols;
        AudioPlayer player;
        bool soundOn = true, phoneMute;
        ToolStripMenuItem soundItem, muteItem;
        readonly List<(string Key, ToolStripMenuItem Item)> qualityItems = new List<(string, ToolStripMenuItem)>();
        readonly List<ToolStripMenuItem> monItems = new List<ToolStripMenuItem>();
        string preset = "auto";
        JsonObject serverStats = new JsonObject();
        string conn;
        RectangleF disp = new RectangleF(0, 0, 1, 1);
        double lastMove;
        readonly HashSet<MouseButtons> pressed = new HashSet<MouseButtons>();
        readonly Dictionary<int, JsonObject> keysDown = new Dictionary<int, JsonObject>();
        readonly System.Windows.Forms.Timer titleTimer, viewTimer;
        double fpsT = Clock.Now();
        int framesAt;
        (double T, long B) rxLast = (Clock.Now(), 0);
        int[] sentView;
        int repaintPending;
        RemoteBrowser browser;
        readonly Beam beam;
        // message on the red backdrop
        string msgText, msgDetail, faultNote;
        float msgSize = 15;
        string msgBtnText;
        Action msgBtnFn;
        RectangleF btnRect;
        bool btnHover;
        string closeKey;
        int diagId;
        bool fullScreen;
        FormWindowState preFullState;
        Rectangle preFullBounds;

        public ViewerForm(MainForm app, ClientSession sess, Bridge bridge, Device item, bool reconnect = false)
        {
            this.app = app;
            Sess = sess;
            this.bridge = bridge;
            Item = item;
            DevName = item?.Name ?? sess.Host;
            IsPhone = sess.IsPhone;
            phoneMute = app.Settings.Bool("phone_mute", true);
            remoteSize = ((int)J.Long(sess.Info, "w", 1280), (int)J.Long(sess.Info, "h", 720));
            titleTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            titleTimer.Tick += (s, e) => UpdateTitle();
            viewTimer = new System.Windows.Forms.Timer { Interval = 250 };
            viewTimer.Tick += (s, e) =>
            {
                viewTimer.Stop();
                SendView();
            };
            Text = $"{DevName} — {AppInfo.Name}";
            Icon = T.AppIcon(32);
            BackColor = Color.Black;
            KeyPreview = false;
            AllowDrop = true;

            view = new ScreenView { Dock = DockStyle.Fill };
            beam = new Beam(view) { Bg = Color.Black, Left = "pc", Right = IsPhone ? "phone" : "pc" };
            tbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = T.Panel, Visible = false,
            };
            menu = new MenuStrip
            {
                Renderer = new ToolStripProfessionalRenderer(new DarkColors()), BackColor = T.Panel, ForeColor = T.Text,
                Font = T.F(9.5f),
            };
            Controls.Add(view);
            Controls.Add(tbar);
            if (IsPhone) BuildPhoneBar();
            Controls.Add(menu);
            MainMenuStrip = menu;
            BuildMenu(sess.Info);

            // size: 85 % × 80 % of the screen at most, never larger than the remote
            var wa = System.Windows.Forms.Screen.FromPoint(Cursor.Position).WorkingArea;
            double scale = Math.Min(Math.Min(wa.Width * 0.85 / Math.Max(1, remoteSize.W), wa.Height * 0.80 / Math.Max(1, remoteSize.H)), 1.0);
            int gw = (int)(remoteSize.W * scale), gh = (int)(remoteSize.H * scale);
            if (IsPhone)
            {
                gw = Math.Max(gw, T.D(420));
                MinimumSize = new Size(T.D(320), T.D(300));
            }
            int extra = menu.PreferredSize.Height + (IsPhone ? T.D(70) : 0);
            ClientSize = new Size(gw, gh + extra);
            StartPosition = FormStartPosition.Manual;
            Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + (wa.Height - Height) / 2);

            view.Paint += OnViewPaint;
            view.MouseMove += OnMouseMove;
            view.MouseDown += OnMouseDown;
            view.MouseUp += OnMouseUp;
            view.MouseWheel += OnWheel;
            view.RawKey = OnRawKey;
            view.Resize += (s, e) =>
            {
                viewTimer.Stop();
                viewTimer.Start();
                UpdateBeamBox();
            };
            Deactivate += (s, e) => app.SyncClipboardNow();
            view.AllowDrop = true;                 // drag & drop files onto the picture → send them
            view.DragEnter += (s, e) =>
            {
                if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
            };
            view.DragDrop += (s, e) =>
            {
                if (e.Data?.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                    Upload(files.Where(f => File.Exists(f) || Directory.Exists(f)).ToList());
            };

            bridge.Viewer = this;
            new Thread(ConnLoop) { IsBackground = true, Name = "tailscale-path" }.Start();
            Shown += (s, e) =>
            {
                T.DarkTitle(this);
                view.Focus();
                titleTimer.Start();
                if (IsPhone) SetSound();
                Fx.Play(Fx.CONNECTED);
                UpdateBeamBox();
                if (reconnect) beam.Play(BeamMode.Connected, BeamClear);
                else
                {
                    SetBackdrop(true);
                    beam.Play(BeamMode.Link, BeamClear);
                }
                SendView();
            };
        }

        /// <summary>Runs on the UI thread (from network threads). Never throws.</summary>
        public void Post(Action<ViewerForm> a)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(() =>
                {
                    if (!IsDisposed) a(this);
                }));
            }
            catch { }
        }

        // ------------------------------------------------------------ menu
        sealed class DarkColors : ProfessionalColorTable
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
            public override Color MenuItemPressedGradientBegin => T.Card;
            public override Color MenuItemPressedGradientEnd => T.Card;
            public override Color MenuItemBorder => T.AccentLine;
            public override Color MenuBorder => T.Border;
            public override Color SeparatorDark => T.Border;
            public override Color SeparatorLight => T.Card;
            public override Color CheckBackground => T.AccentLine;
            public override Color CheckSelectedBackground => T.AccentLine;
            public override Color CheckPressedBackground => T.AccentLine;
        }

        static ToolStripMenuItem Mi(string text, Action click = null)
        {
            var it = new ToolStripMenuItem(text) { ForeColor = T.Text };
            if (click != null) it.Click += (s, e) => click();
            return it;
        }

        void BuildMenu(JsonObject info)
        {
            menu.Items.Clear();
            qualityItems.Clear();
            monItems.Clear();
            var q = Mi(L.T("Keyfiyyət", "Quality"));
            foreach (var (key, az, en) in QualityLabels)
            {
                var k = key;
                var it = Mi(L.T(az, en), () => SetPreset(k));
                it.Checked = k == preset;
                qualityItems.Add((k, it));
                q.DropDownItems.Add(it);
            }
            menu.Items.Add(q);

            var mons = info["monitors"] as JsonArray;
            int cur = (int)J.Long(info, "monitor", 1);
            if (mons != null && mons.Count > 2)
            {
                var mm = Mi(L.T("Monitor", "Monitor"));
                for (int i = 0; i < mons.Count; i++)
                {
                    var mo = mons[i] as JsonObject;
                    string text = i == 0 ? L.T("Bütün ekranlar", "All screens") : $"Monitor {i}  ({J.Long(mo, "w", 0)}×{J.Long(mo, "h", 0)})";
                    int idx = i;
                    var it = Mi(text, () => Sess.Event(new JsonObject { ["t"] = "cfg", ["monitor"] = idx }));
                    it.Checked = i == cur;
                    it.Tag = i;
                    monItems.Add(it);
                    mm.DropDownItems.Add(it);
                }
                menu.Items.Add(mm);
            }

            var f = Mi(L.T("Fayllar", "Files"));
            f.DropDownItems.Add(Mi(L.T("Fayl göndər…", "Send files…"), SendFiles));
            f.DropDownItems.Add(Mi(L.T("Qovluq göndər…", "Send folder…"), SendFolder));
            f.DropDownItems.Add(new ToolStripSeparator());
            f.DropDownItems.Add(Mi(IsPhone ? L.T("Telefondan fayl al…", "Get files from phone…")
                                           : L.T("Qarşı kompüterdən fayl al…", "Get files from the other computer…"), OpenBrowser));
            f.DropDownItems.Add(new ToolStripSeparator());
            f.DropDownItems.Add(new ToolStripMenuItem(L.T("(Faylları pəncərəyə sürükləyib də göndərə bilərsən)",
                                                          "(You can also drag files onto the window)")) { Enabled = false });
            menu.Items.Add(f);

            var v = Mi(L.T("Görünüş", "View"));
            v.DropDownItems.Add(Mi(L.T("Orijinal ölçü (1:1)", "Original size (1:1)"), Size1To1));
            v.DropDownItems.Add(Mi(L.T("Tam ekran / geri   (Ctrl+Shift+F12)", "Full screen / back   (Ctrl+Shift+F12)"), ToggleFull));
            menu.Items.Add(v);

            if (IsPhone)
            {
                var ph = Mi(L.T("Telefon", "Phone"));
                foreach (var (az, en, act) in PhoneKeys)
                {
                    var a = act;
                    ph.DropDownItems.Add(Mi(L.T(az, en), () => Phone(a)));
                }
                ph.DropDownItems.Add(new ToolStripSeparator());
                soundItem = Mi(L.T("Telefonun səsini burada eşit", "Hear the phone's sound here"), () =>
                {
                    soundOn = !soundOn;
                    SetSound();
                });
                soundItem.Checked = soundOn;
                muteItem = Mi(L.T("Telefonda səssiz et (səs yalnız kompüterdə)", "Mute the phone (sound only on this computer)"), () =>
                {
                    phoneMute = !phoneMute;
                    SetSound();
                });
                muteItem.Checked = phoneMute;
                ph.DropDownItems.Add(soundItem);
                ph.DropDownItems.Add(muteItem);
                menu.Items.Add(ph);
            }
            else
                menu.Items.Add(Mi(L.T("Tapşırıq meneceri", "Task Manager"), SendTaskManager));
            menu.Items.Add(Mi(L.T("Bağlantını kəs", "Disconnect"), Close));
        }

        void SetPreset(string key)
        {
            preset = key;
            foreach (var (k, it) in qualityItems) it.Checked = k == key;
            Sess.Event(new JsonObject { ["t"] = "cfg", ["preset"] = key });
            view.Focus();
        }

        // ------------------------------------------------------------ phone
        void BuildPhoneBar()
        {
            phoneBar = new Panel { Dock = DockStyle.Bottom, BackColor = T.Panel, Height = T.D(40) };
            phoneGrid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, BackColor = T.Panel };
            foreach (var (az, en, act) in PhoneBar)
            {
                var a = act;
                var b = T.Button(L.T(az, en), () => Phone(a), "dark", 9, true, 4, 3);
                b.AutoSize = false;
                b.Dock = DockStyle.Fill;
                b.Margin = new Padding(T.D(2));
                b.Height = T.D(28);
                phoneBtns.Add(b);
            }
            soundBtn = T.Button(L.T("🔈 Səs: açıq", "🔈 Sound: on"), () =>
            {
                soundOn = !soundOn;
                SetSound();
            }, "dark", 9, true, 4, 3);
            soundBtn.AutoSize = false;
            soundBtn.Dock = DockStyle.Fill;
            soundBtn.Margin = new Padding(T.D(2));
            soundBtn.Height = T.D(28);
            phoneBtns.Add(soundBtn);
            battLbl = new Label
            {
                Dock = DockStyle.Bottom, Height = T.D(18), ForeColor = T.Muted, BackColor = T.Panel, Font = T.F(9),
                TextAlign = ContentAlignment.MiddleRight, UseMnemonic = false,
            };
            phoneBar.Controls.Add(phoneGrid);
            phoneBar.Controls.Add(battLbl);
            Controls.Add(phoneBar);
            phoneBar.Resize += (s, e) => LayoutPhoneBar();
        }

        void LayoutPhoneBar()
        {
            if (phoneGrid == null) return;
            int width = Math.Max(Math.Max(phoneBar.Width, ClientSize.Width), 200);
            int cols = Math.Max(3, Math.Min(phoneBtns.Count, width / T.D(95)));
            if (cols == phoneCols) return;
            phoneCols = cols;
            phoneGrid.SuspendLayout();
            phoneGrid.Controls.Clear();
            phoneGrid.ColumnStyles.Clear();
            phoneGrid.RowStyles.Clear();
            phoneGrid.ColumnCount = cols;
            int rows = (phoneBtns.Count + cols - 1) / cols;
            phoneGrid.RowCount = rows;
            for (int c = 0; c < cols; c++) phoneGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / cols));
            for (int r = 0; r < rows; r++) phoneGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, T.D(32)));
            for (int i = 0; i < phoneBtns.Count; i++) phoneGrid.Controls.Add(phoneBtns[i], i % cols, i / cols);
            phoneGrid.Height = rows * T.D(32);
            phoneGrid.ResumeLayout();
            phoneBar.Height = rows * T.D(32) + T.D(18);
        }

        void Phone(string action)
        {
            Sess.Event(new JsonObject { ["t"] = "phone", ["a"] = action });
            view.Focus();
        }

        void SetSound()
        {
            if (soundOn && player == null) player = new AudioPlayer();
            else if (!soundOn && player != null)
            {
                player.Close();
                player = null;
            }
            if (phoneMute != app.Settings.Bool("phone_mute", true)) app.Settings.Set("phone_mute", phoneMute);
            Sess.Event(new JsonObject { ["t"] = "audio", ["on"] = soundOn, ["mute"] = phoneMute });
            if (soundBtn != null) soundBtn.Text = soundOn ? L.T("🔈 Səs: açıq", "🔈 Sound: on") : L.T("🔇 Səs: bağlı", "🔇 Sound: off");
            if (soundItem != null) soundItem.Checked = soundOn;
            if (muteItem != null) muteItem.Checked = phoneMute;
        }

        public void OnAudio(Bridge b, byte[] pkt)
        {
            if (b != bridge) return;
            player?.Feed(pkt);
        }

        void SendTaskManager()
        {
            foreach (var (spec, down) in new[] { ("ctrl_l", true), ("shift", true), ("esc", true), ("esc", false), ("shift", false), ("ctrl_l", false) })
                Sess.Event(new JsonObject { ["t"] = down ? "kd" : "ku", ["special"] = spec });
            view.Focus();
        }

        // ------------------------------------------------------------ from the network
        public void OnFrame(Bridge b)
        {
            if (b != bridge || Closed) return;
            if (Interlocked.Exchange(ref repaintPending, 1) == 1) return;     // one repaint at a time
            try
            {
                BeginInvoke(new Action(() =>
                {
                    Interlocked.Exchange(ref repaintPending, 0);
                    if (!IsDisposed) view.Invalidate();
                }));
            }
            catch { Interlocked.Exchange(ref repaintPending, 0); }
        }

        public void OnStats(Bridge b, JsonObject data)
        {
            if (b != bridge) return;
            serverStats = data ?? new JsonObject();
            if (IsPhone && battLbl != null)
            {
                if (J.IsInt(serverStats["battery"], out long bat) && bat >= 0)
                    battLbl.Text = $"{(J.Bool(serverStats, "charging") ? "⚡" : "🔋")} {bat}%";
                if (player?.Error != null)
                    battLbl.Text = L.T("Səs xətası: ", "Sound error: ") + player.Error.Substring(0, Math.Min(60, player.Error.Length));
            }
        }

        public void OnResized(Bridge b, JsonObject info)
        {
            if (b != bridge) return;
            remoteSize = ((int)J.Long(info, "w", remoteSize.W), (int)J.Long(info, "h", remoteSize.H));
            int cur = (int)J.Long(info, "monitor", -1);
            if (cur >= 0) foreach (var it in monItems) it.Checked = (int)it.Tag == cur;
        }

        public void OnListing(Bridge b, JsonObject data)
        {
            if (b != bridge) return;
            if (browser != null && browser.AliveB) browser.OnListing(data);
        }

        void ConnLoop()
        {
            bool warned = false;
            while (!Closed)
            {
                var s = Sess;
                var r = s == null ? null : TsNet.PeerConnection(s.Host);
                if (r != null)
                {
                    var (kind, where) = r.Value;
                    conn = kind == "direct" ? L.T("birbaşa ✓", "direct ✓") : $"RELAY {where} " + L.T("(yavaş)", "(slow)");
                    if (kind == "relay" && !warned)
                    {
                        warned = true;
                        app.Post(() => app.RelayWarning(DevName, where));
                    }
                }
                for (int i = 0; i < 15 && !Closed; i++) Thread.Sleep(1000);
            }
        }

        // ------------------------------------------------------------ picture
        (int dw, int dh, int ox, int oy) Fit(int fw, int fh)
        {
            int cw = Math.Max(1, view.ClientSize.Width), ch = Math.Max(1, view.ClientSize.Height);
            double k = Math.Min((double)cw / fw, (double)ch / fh);
            int dw = Math.Max(1, (int)(fw * k)), dh = Math.Max(1, (int)(fh * k));
            if (Math.Abs(dw - fw) <= 2 && Math.Abs(dh - fh) <= 2)
            {
                dw = fw;
                dh = fh;
            }
            return (dw, dh, (cw - dw) / 2, (ch - dh) / 2);
        }

        void OnViewPaint(object sender, PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Color.Black);
            var b = bridge;
            if (b != null)
            {
                lock (b.Lk)
                {
                    var full = b.Full;
                    if (full != null)
                    {
                        var (dw, dh, ox, oy) = Fit(full.Width, full.Height);
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.InterpolationMode = (dw == full.Width && dh == full.Height) ? InterpolationMode.NearestNeighbor : InterpolationMode.Bilinear;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                        g.DrawImage(full, new Rectangle(ox, oy, dw, dh));
                        g.CompositingMode = CompositingMode.SourceOver;
                        disp = new RectangleF(ox, oy, dw, dh);
                    }
                }
            }
            if (beam.Mode != BeamMode.Idle || msgText != null)
            {
                var st = g.Save();
                g.PixelOffsetMode = PixelOffsetMode.Default;
                g.ScaleTransform(T.Scale, T.Scale);
                beam.Draw(g);
                DrawMessage(g);
                g.Restore(st);
            }
        }

        (float W, float H) LogicalSize() => (view.ClientSize.Width / T.Scale, view.ClientSize.Height / T.Scale);

        void UpdateBeamBox()
        {
            var (cw, ch) = LogicalSize();
            float bw = Math.Min(420, Math.Max(200, cw - 40)), bh = 120;
            beam.Box = new RectangleF(cw / 2 - bw / 2, ch / 2 - bh - 10, bw, bh);
            if (beam.Backdrop != null) beam.Backdrop = new RectangleF(0, 0, cw, ch);
            view.Invalidate();
        }

        void SetBackdrop(bool on)
        {
            var (cw, ch) = LogicalSize();
            beam.Backdrop = on ? new RectangleF(0, 0, cw, ch) : (RectangleF?)null;
        }

        void BeamPlay(BeamMode mode, Action done = null, bool? backdrop = null)
        {
            if (Closed) return;
            UpdateBeamBox();
            bool full = backdrop ?? (mode == BeamMode.Link || mode == BeamMode.Lost || mode == BeamMode.Retry);
            SetBackdrop(full);
            beam.Play(mode, done);
        }

        void BeamClear()
        {
            beam.Backdrop = null;
            beam.Stop();
        }

        void BeamLost(bool retry) => BeamPlay(BeamMode.Lost, retry ? () => BeamPlay(BeamMode.Retry) : (Action)null);

        void Msg(string text, float size = 15, string btnText = null, Action btnFn = null, string detail = "")
        {
            msgText = text;
            msgSize = size;
            msgBtnText = btnText;
            msgBtnFn = btnFn;
            msgDetail = detail;
            view.Invalidate();
        }

        void ClearMsg()
        {
            msgText = null;
            msgBtnText = null;
            msgBtnFn = null;
            msgDetail = null;
            faultNote = null;
            btnRect = RectangleF.Empty;
            view.Invalidate();
        }

        static Font Px(float pt, bool bold) => new Font(T.FontName, pt * 96f / 72f, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);

        void DrawMessage(Graphics g)
        {
            if (msgText == null) return;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            var (cw, ch) = LogicalSize();
            float y = ch / 2 + 30;
            float width = Math.Max(200, cw - 80);
            using (var f = Px(msgSize, true))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center })
            {
                var sz = g.MeasureString(msgText, f, (int)width, sf);
                g.DrawString(msgText, f, Brushes.White, new RectangleF(cw / 2 - width / 2, y, width, sz.Height + 4), sf);
                y += sz.Height;
            }
            if (!string.IsNullOrEmpty(msgDetail))
            {
                float dwid = Math.Max(200, Math.Min(cw - 60, 520));
                using var f = Px(10, false);
                using var b = new SolidBrush(T.C("#f3dede"));
                var sz = g.MeasureString(msgDetail, f, (int)dwid);
                g.DrawString(msgDetail, f, b, new RectangleF(cw / 2 - dwid / 2, y + 10, dwid, sz.Height + 4));
                y += 10 + sz.Height;
            }
            if (!string.IsNullOrEmpty(faultNote))
            {
                using var f = Px(12, true);
                using var b = new SolidBrush(T.C("#ffd27a"));
                using var sf = new StringFormat { Alignment = StringAlignment.Center };
                var sz = g.MeasureString(faultNote, f, (int)width, sf);
                g.DrawString(faultNote, f, b, new RectangleF(cw / 2 - width / 2, y + 10, width, sz.Height + 4), sf);
                y += 10 + sz.Height;
            }
            if (msgBtnText != null)
            {
                using var f = Px(12, true);
                var text = msgBtnText;
                var sz = g.MeasureString(text, f);
                float bw = sz.Width + 36, bh = sz.Height + 18;
                btnRect = new RectangleF(cw / 2 - bw / 2, y + 22 - bh / 2 + 9, bw, bh);
                using (var b = new SolidBrush(btnHover ? T.C("#d32f2f") : T.C("#b71c1c"))) g.FillRectangle(b, btnRect);
                using (var p = new Pen(T.C("#ff6b6b"))) g.DrawRectangle(p, btnRect.X, btnRect.Y, btnRect.Width, btnRect.Height);
                using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(text, f, Brushes.White, btnRect, sf);
            }
            else
                btnRect = RectangleF.Empty;
        }

        bool OnMessageButton(Point p) =>
            msgBtnText != null && !btnRect.IsEmpty && btnRect.Contains(p.X / T.Scale, p.Y / T.Scale);

        void SendView()
        {
            int cw = view.ClientSize.Width, ch = view.ClientSize.Height;
            if (cw <= 50 || ch <= 50) return;
            if (sentView != null && sentView[0] == cw && sentView[1] == ch) return;
            sentView = new[] { cw, ch };
            Sess.Event(new JsonObject { ["t"] = "cfg", ["view"] = new JsonArray((JsonNode)cw, (JsonNode)ch) });
        }

        void UpdateTitle()
        {
            if (Closed || !Alive) return;
            double now = Clock.Now();
            double dt = Math.Max(0.001, now - fpsT);
            int frames;
            var b = bridge;
            lock (b.Lk) frames = b.Frames;
            double fps = (frames - framesAt) / dt;
            framesAt = frames;
            fpsT = now;
            var (t0, b0) = rxLast;
            long rx = Sess.RxBytes;
            double kb = (rx - b0) / Math.Max(0.001, now - t0) / 1024;
            rxLast = (now, rx);
            var st = serverStats;
            var parts = new List<string> { $"{fps:0} " + L.T("kadr/san", "fps"), $"{kb:0} KB/s" };
            if (J.Bool(st, "overlay_hidden"))
                parts.Insert(0, L.T("⚠ Telefonun yuxarı paneli görünmür — telefonda Əlçatımlılıq → SamirBeam-ı söndürüb yenidən aç (Android 11+ lazımdır)",
                                    "⚠ The phone's top panel isn't visible — on the phone turn Accessibility → SamirBeam off and on again (needs Android 11+)"));
            if (J.Long(st, "cap_err", 0) >= 3 && !IsPhone)
                parts.Insert(0, L.T("⚠ Qarşı kompüterin ekranı tutulmur (kilid ekranı, UAC pəncərəsi və ya monitor sönüb) — bağlantı yaşayır. " +
                                    "UAC-ı uzaqdan basmaq üçün orada Ayarlar → Administrator rejimini aç",
                                    "⚠ The other computer's screen can't be captured (lock screen, UAC prompt or monitor off) — the connection is alive. " +
                                    "To answer UAC remotely, turn on Settings → Administrator mode there"));
            if (J.Bool(st, "fg_admin"))
                parts.Insert(0, L.T("⚠ qarşıda admin pəncərə — idarə olunmur (orada Ayarlar → Administrator rejimini aç)",
                                    "⚠ an admin window is in front there — it can't be controlled (turn on Settings → Administrator mode there)"));
            double quiet = Sess.SinceRx;
            if (quiet >= 3) parts.Insert(0, $"⚠ {quiet:0} " + L.T("san cavab yoxdur — yoxlanılır…", "s no reply — checking…"));
            else if (kb >= 20 && fps < 1 && !IsPhone)
                parts.Insert(0, L.T("⏳ zəif internet — görüntü yüklənir…", "⏳ slow internet — picture loading…"));
            if (st.ContainsKey("rtt")) parts.Add(L.T("gecikmə", "latency") + $" {J.Long(st, "rtt", 0)} ms");
            if (J.Long(st, "lvl", 0) != 0) parts.Add(L.T("keyfiyyət", "quality") + $" {J.Long(st, "lvl", 0)}/{J.Long(st, "lvls", 5)}");
            if (conn != null) parts.Add(conn);
            Text = $"{DevName} — " + string.Join(" · ", parts) + $" — {AppInfo.Name}";
        }

        void Size1To1()
        {
            if (fullScreen) ToggleFull();
            WindowState = FormWindowState.Normal;
            int extra = menu.Height + (tbar.Visible ? tbar.Height : 0) + (phoneBar != null ? phoneBar.Height : 0);
            ClientSize = new Size(remoteSize.W, remoteSize.H + extra);
        }

        void ToggleFull()
        {
            if (!fullScreen)
            {
                preFullState = WindowState;
                preFullBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
                fullScreen = true;
                menu.Visible = false;
                FormBorderStyle = FormBorderStyle.None;
                WindowState = FormWindowState.Normal;
                Bounds = System.Windows.Forms.Screen.FromControl(this).Bounds;
            }
            else
            {
                fullScreen = false;
                menu.Visible = true;
                FormBorderStyle = FormBorderStyle.Sizable;
                Bounds = preFullBounds;
                WindowState = preFullState;
            }
            view.Focus();
        }

        // ------------------------------------------------------------ mouse / keyboard
        (double X, double Y) Norm(Point p) => ((p.X - disp.X) / disp.Width, (p.Y - disp.Y) / disp.Height);

        static string BtnName(MouseButtons b) => b == MouseButtons.Right ? "right" : b == MouseButtons.Middle ? "middle" : "left";

        void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (msgBtnText != null)
            {
                bool h = OnMessageButton(e.Location);
                if (h != btnHover)
                {
                    btnHover = h;
                    view.Cursor = h ? Cursors.Hand : Cursors.Default;
                    view.Invalidate();
                }
            }
            if (!Alive) return;
            double now = Clock.Now();
            if (now - lastMove < 0.025) return;
            lastMove = now;
            var (x, y) = Norm(e.Location);
            Sess.Event(new JsonObject { ["t"] = "move", ["x"] = Math.Min(Math.Max(x, 0.0), 1.0), ["y"] = Math.Min(Math.Max(y, 0.0), 1.0) });
        }

        void OnMouseDown(object sender, MouseEventArgs e)
        {
            view.Focus();
            if (e.Button == MouseButtons.Left && OnMessageButton(e.Location))
            {
                msgBtnFn?.Invoke();
                return;
            }
            if (!Alive || (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right && e.Button != MouseButtons.Middle)) return;
            var (x, y) = Norm(e.Location);
            double tx = 14 / Math.Max(disp.Width, 1), ty = 14 / Math.Max(disp.Height, 1);
            bool inside = -tx <= x && x <= 1.0 + tx && -ty <= y && y <= 1.0 + ty;
            if (!inside) return;
            pressed.Add(e.Button);
            Sess.Event(new JsonObject
            {
                ["t"] = "down", ["b"] = BtnName(e.Button), ["x"] = Math.Min(Math.Max(x, 0.0), 1.0), ["y"] = Math.Min(Math.Max(y, 0.0), 1.0),
            });
        }

        void OnMouseUp(object sender, MouseEventArgs e)
        {
            if (!pressed.Remove(e.Button) || !Alive) return;
            var (x, y) = Norm(e.Location);
            Sess.Event(new JsonObject
            {
                ["t"] = "up", ["b"] = BtnName(e.Button), ["x"] = Math.Min(Math.Max(x, 0.0), 1.0), ["y"] = Math.Min(Math.Max(y, 0.0), 1.0),
            });
        }

        void OnWheel(object sender, MouseEventArgs e)
        {
            if (!Alive) return;
            int dy = e.Delta / 120;
            if (dy == 0) dy = e.Delta > 0 ? 1 : -1;
            Sess.Event(new JsonObject { ["t"] = "scroll", ["dy"] = dy });
        }

        [DllImport("user32.dll")] static extern bool GetKeyboardState(byte[] state);
        [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
        [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint code, uint type);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int ToUnicodeEx(uint vk, uint scan, byte[] state, [Out] char[] buf, int bufLen, uint flags, IntPtr hkl);

        static string Special(int vk, bool ext, uint scan)
        {
            switch (vk)
            {
                case 0x0D: return "enter";
                case 0x08: return "backspace";
                case 0x09: return "tab";
                case 0x1B: return "esc";
                case 0x20: return "space";
                case 0x2E: return "delete";
                case 0x2D: return "insert";
                case 0x24: return "home";
                case 0x23: return "end";
                case 0x21: return "page_up";
                case 0x22: return "page_down";
                case 0x25: return "left";
                case 0x27: return "right";
                case 0x26: return "up";
                case 0x28: return "down";
                case 0x10:
                {
                    uint v = MapVirtualKeyW(scan, 3);          // MAPVK_VSC_TO_VK_EX → left/right shift
                    return v == 0xA1 ? "shift_r" : "shift";
                }
                case 0xA0: return "shift";
                case 0xA1: return "shift_r";
                case 0x11: return ext ? "ctrl_r" : "ctrl_l";
                case 0xA2: return "ctrl_l";
                case 0xA3: return "ctrl_r";
                case 0x12: return ext ? "alt_r" : "alt_l";
                case 0xA4: return "alt_l";
                case 0xA5: return "alt_r";
                case 0x14: return "caps_lock";
                case 0x90: return "num_lock";
                case 0x91: return "scroll_lock";
                case 0x5B: return "cmd";
                case 0x5C: return "cmd_r";
                case 0x5D: return "menu";
                case 0x2C: return "print_screen";
                case 0x13: return "pause";
            }
            if (vk >= 0x70 && vk <= 0x7B) return "f" + (vk - 0x70 + 1);
            return null;
        }

        /// <summary>The character a key produces (like Tk's e.char); with Ctrl held → the plain lowercase key.</summary>
        static string CharOf(int vk, uint scan)
        {
            var ks = new byte[256];
            if (!GetKeyboardState(ks)) return null;
            bool ctrl = (ks[0x11] & 0x80) != 0, alt = (ks[0x12] & 0x80) != 0;
            if (ctrl && !alt)
            {
                ks[0x11] = ks[0xA2] = ks[0xA3] = 0;
                ks[0x10] = ks[0xA0] = ks[0xA1] = 0;
                ks[0x14] = 0;
            }
            var buf = new char[8];
            int n = ToUnicodeEx((uint)vk, scan, ks, buf, buf.Length, 4, GetKeyboardLayout(0));
            if (n != 1) return null;                     // dead key, nothing, or several characters
            char c = buf[0];
            if (char.IsControl(c)) return null;
            return ctrl && !alt ? char.ToLowerInvariant(c).ToString() : c.ToString();
        }

        void OnRawKey(bool down, int vk, long lp)
        {
            uint scan = (uint)((lp >> 16) & 0xFF);
            bool ext = ((lp >> 24) & 1) != 0;
            string t = down ? "kd" : "ku";
            bool ctrl = (Control.ModifierKeys & Keys.Control) != 0, shift = (Control.ModifierKeys & Keys.Shift) != 0;
            if (vk == 0x7B && ctrl && shift)               // Ctrl+Shift+F12 — full screen (stays here)
            {
                if (down) ToggleFull();
                return;
            }
            if (!Alive) return;
            if (down && ctrl && vk == 0x56) app.SyncClipboardNow();     // Ctrl+V: send the clipboard before pasting
            JsonObject ev;
            if (!down && keysDown.TryGetValue(vk, out var prev))
            {
                keysDown.Remove(vk);
                ev = (JsonObject)prev.DeepClone();
                ev["t"] = "ku";
                Sess.Event(ev);
                return;
            }
            var sp = Special(vk, ext, scan);
            if (sp != null) ev = new JsonObject { ["t"] = t, ["special"] = sp };
            else
            {
                var ch = CharOf(vk, scan);
                if (ch == null) return;
                ev = new JsonObject { ["t"] = t, ["ch"] = ch };
            }
            if (down) keysDown[vk] = (JsonObject)ev.DeepClone();
            Sess.Event(ev);
        }

        /// <summary>Releases every key/button still held on the remote (window lost focus or closed).</summary>
        void ReleaseHeld()
        {
            if (!Alive) return;
            foreach (var ev in keysDown.Values.ToList())
            {
                var up = (JsonObject)ev.DeepClone();
                up["t"] = "ku";
                Sess.Event(up);
            }
            keysDown.Clear();
        }

        protected override void OnDeactivate(EventArgs e)
        {
            ReleaseHeld();
            base.OnDeactivate(e);
        }

        // ------------------------------------------------------------ disconnect / reconnect
        public void OnClosed(Bridge b)
        {
            if (b != bridge || Closed) return;
            keysDown.Clear();
            pressed.Clear();
            faultNote = null;
            var s = Sess;
            if (s.Kicked != null)
            {
                Diagnose(true);
                Fx.Play(Fx.LOST);
                var who = IsPhone ? L.T("telefonda", "on the phone") : L.T("qarşı kompüterdə", "on the other computer");
                DisconnectedUi(L.T("Qarşı tərəf bağlantını kəsdi.", "The other side ended the connection."),
                               L.T($"• {char.ToUpper(who[0]) + who.Substring(1)} «Bağlantını kəs» basıldı və ya paylaşım dayandırıldı.",
                                   $"• «Disconnect» was pressed or sharing was stopped {who}."));
                return;
            }
            closeKey = s.StallReason == "dead" ? "dead" : (s.EndError != null ? Reasons.ErrorKey(s.EndError) : "closed");
            Diagnose();
            if (app.BeginAutoReconnect(this))
            {
                Fx.Play(Fx.LOST);
                BeamLost(true);
                Text = $"{DevName} — " + L.T("yenidən qoşulur…", "reconnecting…") + $" — {AppInfo.Name}";
                if (s.StallReason == "stalled") Msg(L.T("Görüntü ilişmişdi — axın yenidən başladılır…", "The picture got stuck — restarting the stream…"));
                else Msg(L.T("Bağlantı qırıldı — avtomatik yenidən qoşulur…", "Connection lost — reconnecting automatically…"), 14);
                return;
            }
            Fx.Play(Fx.LOST);
            DisconnectedUi(L.T("Bağlantı kəsildi.", "Disconnected."));
        }

        void DisconnectedUi(string text, string detail = "")
        {
            Text = $"{DevName} — " + L.T("BAĞLANTI KƏSİLDİ", "DISCONNECTED") + $" — {AppInfo.Name}";
            BeamLost(false);
            Msg(text, 15, L.T("Yenidən qoşul", "Reconnect"), ManualReconnect, detail);
        }

        void ManualReconnect()
        {
            if (Closed) return;
            if (app.BeginAutoReconnect(this))
            {
                BeamPlay(BeamMode.Retry);
                faultNote = null;
                Msg(L.T("Yenidən qoşulur…", "Reconnecting…"));
                Text = $"{DevName} — " + L.T("yenidən qoşulur…", "reconnecting…") + $" — {AppInfo.Name}";
            }
        }

        public void RetryStatus(int n, int total, string key)
        {
            if (Closed) return;
            closeKey = key ?? closeKey ?? "closed";
            var head = L.T("Bağlantı qırıldı — avtomatik yenidən qoşulur…", "Connection lost — reconnecting automatically…");
            if (n > 0) head += $" ({n}/{total})";
            Msg(head, 14);
            Diagnose();
        }

        public void ReconnectFailed(string key)
        {
            if (Closed) return;
            key ??= closeKey ?? "closed";
            if (key is "password" or "busy" or "rejected" or "old" or "blocked" or "tls_required" or "locked")
            {
                var (title, body) = Reasons.Text(key, IsPhone);
                Diagnose(true);
                DisconnectedUi(title, body);
                return;
            }
            Diagnose();
            DisconnectedUi(L.T("Avtomatik yenidən qoşulma alınmadı.", "Automatic reconnect failed."));
        }

        /// <summary>Whose side is the problem on? Internet here → the remote (red), otherwise this computer.</summary>
        void Diagnose(bool kicked = false)
        {
            int my = ++diagId;
            var ck = closeKey;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string fault = kicked ? "right" : (ck == "unreachable" ? "left" : (ClientNet.InternetOk() ? "right" : "left"));
                Post(v =>
                {
                    if (Closed || my != diagId) return;
                    beam.SetFault(fault);
                    faultNote = FaultText(fault, kicked);
                    view.Invalidate();
                });
            });
        }

        string FaultText(string fault, bool kicked)
        {
            if (kicked) return "";
            if (fault == "left") return L.T("⚠ Problem bu kompüterdədir: internet bağlantısı yoxdur.", "⚠ The problem is on this computer: no internet connection.");
            if (IsPhone)
                return L.T("⚠ Problem telefondadır: ekran kilidlənib və ya ekran paylaşımı dayandı, internet kəsilib, SamirBeam bağlanıb.",
                           "⚠ The problem is on the phone: the screen was locked or screen sharing stopped, the internet dropped, or SamirBeam was closed.");
            return L.T("⚠ Problem kompüterdədir: kompüter sönülü və ya yuxudadır, SamirBeam bağlanıb və ya internet kəsilib.",
                       "⚠ The problem is on the computer: it's off or asleep, SamirBeam was closed, or the internet dropped.");
        }

        /// <summary>The automatic reconnect succeeded: continue in the same window with the new session.</summary>
        public void Attach(ClientSession s, Bridge b, Device item)
        {
            var old = bridge;
            if (old != null) old.Viewer = null;
            Sess = s;
            bridge = b;
            if (item != null) Item = item;
            b.Viewer = this;
            IsPhone = s.IsPhone;
            remoteSize = ((int)J.Long(s.Info, "w", remoteSize.W), (int)J.Long(s.Info, "h", remoteSize.H));
            sentView = null;
            keysDown.Clear();
            pressed.Clear();
            framesAt = 0;
            rxLast = (Clock.Now(), 0);
            fpsT = Clock.Now();
            ClearMsg();
            BuildMenu(s.Info);
            if (preset != "auto") Sess.Event(new JsonObject { ["t"] = "cfg", ["preset"] = preset });
            if (IsPhone) SetSound();
            SendView();
            Fx.Play(Fx.CONNECTED);
            BeamPlay(BeamMode.Connected, BeamClear, false);
            Text = $"{DevName} — {AppInfo.Name}";
            if (old != null && old != b)
                lock (old.Lk)
                {
                    old.Full?.Dispose();
                    old.Full = null;
                }
        }

        // ------------------------------------------------------------ files
        void SendFiles()
        {
            using var d = new OpenFileDialog { Multiselect = true, Title = L.T("Göndəriləcək fayllar", "Files to send") };
            if (d.ShowDialog(this) == DialogResult.OK && d.FileNames.Length > 0) Upload(d.FileNames.ToList());
        }

        void SendFolder()
        {
            using var d = new FolderBrowserDialog { UseDescriptionForTitle = true, Description = L.T("Göndəriləcək qovluq", "Folder to send") };
            if (d.ShowDialog(this) == DialogResult.OK) Upload(new List<string> { d.SelectedPath });
        }

        static string Names(List<string> paths)
        {
            var n = Path.GetFileName(paths[0].TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(n)) n = paths[0];
            return n + (paths.Count > 1 ? L.T(" və ", " and ") + (paths.Count - 1) + L.T(" başqa", " more") : "");
        }

        void Upload(List<string> paths)
        {
            if (!Alive || paths.Count == 0) return;
            TransferRow row = null;
            var tr = Sess.Upload(paths, t => Post(v => row?.Update()), t => Post(v => row?.Done()));
            row = new TransferRow(this, tr, L.T("⬆ Göndərilir: ", "⬆ Sending: ") + Names(paths));
        }

        public void Download(List<string> paths, string dest)
        {
            if (!Alive || paths.Count == 0) return;
            TransferRow row = null;
            var tr = Sess.Download(paths, dest, t => Post(v => row?.Update()), t => Post(v => row?.Done()));
            row = new TransferRow(this, tr, L.T("⬇ Endirilir: ", "⬇ Downloading: ") + Names(paths));
        }

        public void AddTransferRow(TransferRow r)
        {
            tbar.Controls.Add(r.Frame);
            tbar.Visible = true;
        }

        public void RemoveTransferRow(TransferRow r)
        {
            if (IsDisposed) return;
            tbar.Controls.Remove(r.Frame);
            r.Frame.Dispose();
            if (tbar.Controls.Count == 0) tbar.Visible = false;
        }

        void OpenBrowser()
        {
            if (browser != null && browser.AliveB)
            {
                browser.Activate();
                return;
            }
            browser = new RemoteBrowser(this);
            browser.Show(this);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            ReleaseHeld();
            Closed = true;
            titleTimer.Stop();
            viewTimer.Stop();
            beam.Stop();
            player?.Close();
            player = null;
            try { Sess.Close(); } catch { }
            if (bridge != null) bridge.Viewer = null;
            if (browser != null && browser.AliveB) browser.Close();
            app.ViewerClosed(this);
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                titleTimer.Dispose();
                viewTimer.Dispose();
                var b = bridge;
                if (b != null)
                    lock (b.Lk)
                    {
                        b.Full?.Dispose();
                        b.Full = null;
                    }
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>The remote file browser (download files from the other computer / phone).</summary>
    sealed class RemoteBrowser : Form
    {
        readonly ViewerForm v;
        public bool AliveB = true;
        long req = -1;
        string path = "", parent;
        readonly TextBox addr;
        readonly ListView list;
        readonly Label status;

        public RemoteBrowser(ViewerForm viewer)
        {
            v = viewer;
            Text = $"{viewer.DevName} — " + L.T("fayllar", "files");
            Icon = T.AppIcon(32);
            BackColor = T.Panel;
            ForeColor = T.Text;
            Font = T.F(10);
            Size = new Size(T.D(720), T.D(480));
            StartPosition = FormStartPosition.CenterParent;

            var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, BackColor = T.Panel, Padding = new Padding(T.D(8)), WrapContents = false };
            top.Controls.Add(T.Button(L.T("⬆ Yuxarı", "⬆ Up"), Up, "dark", 9, true, 8, 3));
            var home = T.Button("🏠", () => Go(""), "dark", 9, false, 8, 3);
            home.Margin = new Padding(T.D(4), 0, T.D(4), 0);
            top.Controls.Add(home);
            addr = T.Entry(60, false, 10);
            addr.Width = T.D(440);
            addr.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.SuppressKeyPress = true;
                    Go(addr.Text.Trim());
                }
            };
            top.Controls.Add(addr);
            var refresh = T.Button(L.T("Yenilə", "Refresh"), () => Go(path), "dark", 9, true, 8, 3);
            refresh.Margin = new Padding(T.D(4), 0, 0, 0);
            top.Controls.Add(refresh);

            list = new ListView
            {
                Dock = DockStyle.Fill, View = System.Windows.Forms.View.Details, FullRowSelect = true, MultiSelect = true,
                BackColor = T.Card, ForeColor = T.Text, BorderStyle = BorderStyle.None, HideSelection = false, Font = T.F(10),
            };
            list.Columns.Add(L.T("Ad", "Name"), T.D(380));
            list.Columns.Add(L.T("Ölçü", "Size"), T.D(90), HorizontalAlignment.Right);
            list.Columns.Add(L.T("Dəyişmə tarixi", "Modified"), T.D(150));
            list.DoubleClick += (s, e) => OnDouble();
            list.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Enter) OnDouble();
                else if (e.KeyCode == Keys.Back) Up();
            };

            var bottom = new Panel { Dock = DockStyle.Bottom, Height = T.D(46), BackColor = T.Panel, Padding = new Padding(T.D(8)) };
            status = T.Label(L.T("Yüklənir…", "Loading…"), 9, false, T.Muted);
            status.Dock = DockStyle.Left;
            status.AutoSize = false;
            status.Width = T.D(480);
            status.TextAlign = ContentAlignment.MiddleLeft;
            var dl = T.Button(L.T("⬇ Seçilənləri endir", "⬇ Download selected"), Download);
            dl.Dock = DockStyle.Right;
            bottom.Controls.Add(status);
            bottom.Controls.Add(dl);

            Controls.Add(list);
            Controls.Add(top);
            Controls.Add(bottom);
            Shown += (s, e) =>
            {
                T.DarkTitle(this);
                Go("");
            };
            FormClosed += (s, e) => AliveB = false;
        }

        void SetStatus(string text, Color c)
        {
            status.Text = text;
            status.ForeColor = c;
        }

        void Go(string p)
        {
            if (!v.Alive)
            {
                SetStatus(L.T("Bağlantı yoxdur.", "Not connected."), T.Accent);
                return;
            }
            SetStatus(L.T("Yüklənir…", "Loading…"), T.Muted);
            req = v.Sess.RequestList(p);
        }

        void Up()
        {
            if (!string.IsNullOrEmpty(path)) Go(parent ?? "");
        }

        public void OnListing(JsonObject d)
        {
            if (J.Long(d, "req", -2) != req) return;
            var err = J.Str(d, "err", null);
            if (!string.IsNullOrEmpty(err))
            {
                SetStatus(L.T("Açmaq olmadı: ", "Couldn't open: ") + err, T.Accent);
                return;
            }
            path = J.Str(d, "path", "") ?? "";
            parent = J.Str(d, "parent", null);
            addr.Text = path;
            list.BeginUpdate();
            list.Items.Clear();
            int n = 0;
            if (d["entries"] is JsonArray entries)
            {
                foreach (var en in entries)
                {
                    if (en is not JsonObject e) continue;
                    bool isDir = J.Bool(e, "d");
                    var it = new ListViewItem((isDir ? "📁  " : "📄  ") + J.Str(e, "n", ""));
                    it.SubItems.Add(isDir ? "" : Fmt.Size(J.Long(e, "s", 0)));
                    double m = J.Dbl(e, "m", 0);
                    it.SubItems.Add(m > 0 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(m * 1000)).LocalDateTime.ToString("dd.MM.yyyy HH:mm") : "");
                    it.Tag = (JsonObject)e.DeepClone();
                    list.Items.Add(it);
                    n++;
                }
            }
            list.EndUpdate();
            SetStatus(!string.IsNullOrEmpty(path) ? $"{n} " + L.T("element", "items") : L.T("Başlanğıc", "Start"), T.Muted);
        }

        void OnDouble()
        {
            var sel = list.SelectedItems.Cast<ListViewItem>().ToList();
            if (sel.Count == 1 && sel[0].Tag is JsonObject e && J.Bool(e, "d")) Go(J.Str(e, "p", ""));
            else if (sel.Count > 0) Download();
        }

        void Download()
        {
            var sel = list.SelectedItems.Cast<ListViewItem>().Select(i => i.Tag as JsonObject).Where(o => o != null).ToList();
            if (sel.Count == 0)
            {
                SetStatus(L.T("Əvvəl fayl və ya qovluq seç.", "Select a file or folder first."), T.Orange);
                return;
            }
            if (string.IsNullOrEmpty(path))
            {
                SetStatus(L.T("Disk və ya qovluğun özünü yox, içindəkiləri seç.", "Select the contents, not the drive or folder itself."), T.Orange);
                return;
            }
            using var dlg = new FolderBrowserDialog
            {
                UseDescriptionForTitle = true, Description = L.T("Harada saxlanılsın?", "Where to save?"), SelectedPath = KnownFolders.Downloads(),
            };
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            v.Download(sel.Select(o => J.Str(o, "p", "")).ToList(), Path.GetFullPath(dlg.SelectedPath));
            SetStatus(L.T("Endirmə başladı — gedişatı əsas pəncərənin altında görə bilərsən.", "Download started — see progress at the bottom of the main window."), T.Green);
        }
    }
}
