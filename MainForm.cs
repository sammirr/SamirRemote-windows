// Main window: this computer's address, access mode, password, the active session, settings and the log.
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace SamirBeam
{
    sealed class MainForm : Form, IHostCallbacks
    {
        readonly Settings settings;
        readonly bool startHidden;
        bool allowShow;
        bool reallyExit;
        HostServer host;
        string hostError;
        string sessionText;
        string lastClip;
        readonly NotifyIcon tray;
        readonly ContextMenuStrip trayMenu;
        readonly List<string> logLines = new List<string>();
        bool trayHintShown;

        // controls (rebuilt when the language changes)
        FlowLayoutPanel root;
        Label lblStatus, lblAddr, lblPw, lblSession;
        TextBox txtName;
        ComboBox cmbMode, cmbLang;
        CheckBox chkHost, chkClip, chkAuto, chkTray;
        Button btnDisconnect;
        ListBox lstLog;

        static readonly string[] ModeKeys = { AppInfo.ModePassword, AppInfo.ModeAsk, AppInfo.ModeBoth };

        static string ModeText(string key) => key switch
        {
            AppInfo.ModeAsk => L.T("Təsdiq ilə (şifrəsiz, \"İcazə ver\" basılmalıdır)", "With approval (no password, \"Allow\" must be pressed)"),
            AppInfo.ModeBoth => L.T("Şifrə + təsdiq", "Password + approval"),
            _ => L.T("Şifrə ilə (avtomatik qəbul)", "With password (accepted automatically)"),
        };

        public MainForm(Settings settings, Socket instanceSock, bool startHidden)
        {
            this.settings = settings;
            this.startHidden = startHidden;
            allowShow = !startHidden;
            Text = AppInfo.Name + " C#";
            Icon = Theme.MakeIcon(64);
            BackColor = Theme.Bg;
            ForeColor = Theme.Text;
            Font = Theme.F(9.5f);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(560, 720);
            MinimumSize = new Size(480, 480);

            trayMenu = new ContextMenuStrip();
            tray = new NotifyIcon { Icon = Theme.MakeIcon(32), Text = AppInfo.Name, Visible = true, ContextMenuStrip = trayMenu };
            tray.DoubleClick += (s, e) => ShowMain();
            BuildTrayMenu();

            BuildUi();
            _ = Handle;            // create the window handle now, on the UI thread (network threads post to it)
            SingleInstance.Listen(instanceSock, () => SafeInvoke(ShowMain));
            Autostart.Refresh();
            StartHost();
        }

        // ------------------------------------------------ hidden start (tray)
        protected override void SetVisibleCore(bool value)
        {
            if (!allowShow)
            {
                value = false;
                if (!IsHandleCreated) CreateHandle();
            }
            base.SetVisibleCore(value);
        }

        void ShowMain()
        {
            allowShow = true;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        void SafeInvoke(Action a)
        {
            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke(a);
            }
            catch { }
        }

        void BuildTrayMenu()
        {
            trayMenu.Items.Clear();
            trayMenu.Items.Add(L.T("Aç", "Open"), null, (s, e) => ShowMain());
            trayMenu.Items.Add(L.T("Bağlantını kəs", "Disconnect"), null, (s, e) => host?.Kick());
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add(L.T("Çıxış", "Exit"), null, (s, e) => ExitApp());
        }

        // ------------------------------------------------ UI
        static FlowLayoutPanel Card(string title)
        {
            var c = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Theme.Panel, Padding = new Padding(16, 12, 16, 12),
                Margin = new Padding(0, 0, 0, 12), MinimumSize = new Size(500, 0),
            };
            c.Controls.Add(Theme.Lbl(title, 11, true, Theme.Green));
            return c;
        }

        static FlowLayoutPanel Row()
        {
            return new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.Transparent, Margin = new Padding(0, 2, 0, 2),
            };
        }

        void BuildUi()
        {
            SuspendLayout();
            Controls.Clear();
            root = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
                Padding = new Padding(20, 16, 20, 16), BackColor = Theme.Bg,
            };

            var head = Row();
            head.Controls.Add(Theme.Lbl("SamirBeam", 20, true, Theme.Green));
            head.Controls.Add(new Label
            {
                Text = "C#  v" + AppInfo.Version, AutoSize = true, Font = Theme.F(9), ForeColor = Theme.Muted,
                Margin = new Padding(6, 18, 0, 0),
            });
            root.Controls.Add(head);

            // ---- this computer
            var c1 = Card(L.T("Bu kompüter", "This computer"));
            lblStatus = Theme.Lbl("", 10, true);
            c1.Controls.Add(lblStatus);

            c1.Controls.Add(Theme.Lbl(L.T("Qoşulmaq üçün ünvan:", "Address to connect:"), 9, false, Theme.Muted));
            var rAddr = Row();
            lblAddr = Theme.Lbl("", 14, true);
            var btnCopy = Theme.Btn(L.T("Kopyala", "Copy"));
            btnCopy.Click += (s, e) =>
            {
                var ips = Net.LocalIps();
                if (ips.Count > 0)
                {
                    try { System.Windows.Forms.Clipboard.SetText(ips[0]); } catch { }
                }
            };
            rAddr.Controls.Add(lblAddr);
            rAddr.Controls.Add(btnCopy);
            c1.Controls.Add(rAddr);

            c1.Controls.Add(Theme.Lbl(L.T("Kompüterin adı:", "Computer name:"), 9, false, Theme.Muted));
            var rName = Row();
            txtName = Theme.Box(260);
            txtName.Text = settings.Str("name", "");
            txtName.PlaceholderText = Net.HostName();
            var btnName = Theme.Btn(L.T("Yadda saxla", "Save"));
            btnName.Click += (s, e) =>
            {
                settings.Set("name", txtName.Text.Trim());
                AddLog(L.T("Ad yadda saxlandı.", "Name saved."));
            };
            rName.Controls.Add(txtName);
            rName.Controls.Add(btnName);
            c1.Controls.Add(rName);

            c1.Controls.Add(Theme.Lbl(L.T("Giriş qaydası:", "Access mode:"), 9, false, Theme.Muted));
            cmbMode = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, Width = 420, BackColor = Theme.Panel, ForeColor = Theme.Text,
                FlatStyle = FlatStyle.Flat, Font = Theme.F(9.5f),
            };
            foreach (var k in ModeKeys) cmbMode.Items.Add(ModeText(k));
            cmbMode.SelectedIndex = Math.Max(0, Array.IndexOf(ModeKeys, settings.Mode));
            cmbMode.SelectedIndexChanged += (s, e) => OnModeChanged();
            c1.Controls.Add(cmbMode);

            var rPw = Row();
            var btnPw = Theme.Btn(L.T("Şifrə təyin et", "Set password"), true);
            btnPw.Click += (s, e) => AskPassword();
            lblPw = Theme.Lbl("", 9, false, Theme.Muted);
            lblPw.Margin = new Padding(0, 10, 0, 0);
            rPw.Controls.Add(btnPw);
            rPw.Controls.Add(lblPw);
            c1.Controls.Add(rPw);

            chkHost = Theme.Check(L.T("Bu kompüterə uzaqdan girişə icazə ver", "Allow remote access to this computer"));
            chkHost.Checked = settings.HostEnabled;
            chkHost.CheckedChanged += (s, e) =>
            {
                settings.Set("host_enabled", chkHost.Checked);
                RestartHost();
            };
            c1.Controls.Add(chkHost);
            root.Controls.Add(c1);

            // ---- session
            var c2 = Card(L.T("Bağlantı", "Connection"));
            lblSession = Theme.Lbl("", 10);
            c2.Controls.Add(lblSession);
            btnDisconnect = Theme.Btn(L.T("Bağlantını kəs", "Disconnect"));
            btnDisconnect.Click += (s, e) => host?.Kick();
            c2.Controls.Add(btnDisconnect);
            root.Controls.Add(c2);

            // ---- settings
            var c3 = Card(L.T("Ayarlar", "Settings"));
            chkClip = Theme.Check(L.T("Mübadilə buferini paylaş (kopyala / yapışdır)", "Share the clipboard (copy / paste)"));
            chkClip.Checked = settings.Clipboard;
            chkClip.CheckedChanged += (s, e) => settings.Set("clipboard", chkClip.Checked);
            c3.Controls.Add(chkClip);

            chkAuto = Theme.Check(L.T("Windows açılanda başlasın", "Start with Windows"));
            chkAuto.Checked = Autostart.Get() && Autostart.IsThisExe();
            chkAuto.CheckedChanged += (s, e) =>
            {
                try { Autostart.Set(chkAuto.Checked); }
                catch (Exception ex) { AddLog(ex.Message); }
            };
            c3.Controls.Add(chkAuto);

            chkTray = Theme.Check(L.T("Bağlayanda saatın yanında işləməyə davam etsin", "Keep running next to the clock when closed"));
            chkTray.Checked = settings.TrayOnClose;
            chkTray.CheckedChanged += (s, e) => settings.Set("tray_on_close", chkTray.Checked);
            c3.Controls.Add(chkTray);

            var rLang = Row();
            rLang.Controls.Add(new Label { Text = L.T("Dil:", "Language:"), AutoSize = true, ForeColor = Theme.Muted, Margin = new Padding(0, 7, 8, 0) });
            cmbLang = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, Width = 160, BackColor = Theme.Panel, ForeColor = Theme.Text,
                FlatStyle = FlatStyle.Flat,
            };
            cmbLang.Items.Add("English");
            cmbLang.Items.Add("Azərbaycanca");
            cmbLang.SelectedIndex = L.Lang == "az" ? 1 : 0;
            cmbLang.SelectedIndexChanged += (s, e) =>
            {
                var lang = cmbLang.SelectedIndex == 1 ? "az" : "en";
                if (lang == L.Lang) return;
                settings.Set("lang", lang);
                L.Lang = lang;
                BeginInvoke(new Action(() => { BuildUi(); BuildTrayMenu(); }));
            };
            rLang.Controls.Add(cmbLang);
            c3.Controls.Add(rLang);

            c3.Controls.Add(new Label
            {
                Text = L.T("Bu, SamirBeam-ın yeni C# mühərrikidir. İndi bu kompüterə qoşulmaq olur (telefondan və kompüterdən).\n" +
                           "Başqa cihazı buradan idarə etmək növbəti versiyada gələcək — hələlik bunun üçün 7.x versiyasını istifadə et.",
                           "This is SamirBeam's new C# engine. Phones and computers can connect to this computer now.\n" +
                           "Controlling another device from here comes in the next version — use version 7.x for that for now."),
                AutoSize = true, MaximumSize = new Size(470, 0), ForeColor = Theme.Muted, Font = Theme.F(8.5f),
                Margin = new Padding(0, 10, 0, 0),
            });
            root.Controls.Add(c3);

            // ---- log
            var c4 = Card(L.T("Jurnal", "Log"));
            lstLog = new ListBox
            {
                Width = 468, Height = 130, BackColor = Theme.Bg, ForeColor = Theme.Muted, BorderStyle = BorderStyle.None,
                Font = Theme.F(8.5f), IntegralHeight = false,
            };
            foreach (var l in logLines) lstLog.Items.Add(l);
            c4.Controls.Add(lstLog);
            root.Controls.Add(c4);

            Controls.Add(root);
            ResumeLayout(true);
            RefreshState();
        }

        void RefreshState()
        {
            if (lblStatus == null) return;
            var ips = Net.LocalIps();
            int port = settings.Port;
            lblAddr.Text = ips.Count > 0 ? (port == AppInfo.DefaultPort ? ips[0] : $"{ips[0]}:{port}") : L.T("şəbəkə yoxdur", "no network");
            if (!settings.HostEnabled)
            {
                lblStatus.Text = "○ " + L.T("Uzaqdan giriş söndürülüb", "Remote access is off");
                lblStatus.ForeColor = Theme.Muted;
            }
            else if (hostError != null)
            {
                lblStatus.Text = "● " + hostError;
                lblStatus.ForeColor = Theme.Red;
            }
            else
            {
                lblStatus.Text = "● " + L.T("Hazırdır — qoşulma gözlənilir", "Ready — waiting for connections");
                lblStatus.ForeColor = Theme.Green;
            }
            lblStatus.MaximumSize = new Size(470, 0);
            bool needPw = settings.Mode != AppInfo.ModeAsk;
            lblPw.Text = settings.HasPassword
                ? L.T("Şifrə təyin edilib ✓", "Password is set ✓")
                : (needPw ? L.T("Şifrə hələ yoxdur — qoşulmaq olmaz!", "No password yet — nobody can connect!")
                          : L.T("Şifrə lazım deyil (təsdiq rejimi)", "No password needed (approval mode)"));
            lblPw.ForeColor = !settings.HasPassword && needPw ? Theme.Alert : Theme.Muted;
            lblSession.Text = sessionText ?? L.T("Hazırda heç kim qoşulmayıb.", "No one is connected right now.");
            lblSession.ForeColor = sessionText != null ? Theme.Green : Theme.Muted;
            btnDisconnect.Enabled = sessionText != null;
            tray.Text = AppInfo.Name + (sessionText != null ? " — " + L.T("qoşulub", "connected") : "");
        }

        void AddLog(string msg)
        {
            var line = DateTime.Now.ToString("HH:mm:ss  ") + msg;
            logLines.Add(line);
            if (logLines.Count > 300) logLines.RemoveAt(0);
            if (lstLog != null && !lstLog.IsDisposed)
            {
                lstLog.Items.Add(line);
                if (lstLog.Items.Count > 300) lstLog.Items.RemoveAt(0);
                lstLog.TopIndex = Math.Max(0, lstLog.Items.Count - 1);
            }
        }

        void OnModeChanged()
        {
            int i = cmbMode.SelectedIndex;
            if (i < 0 || i >= ModeKeys.Length) return;
            var key = ModeKeys[i];
            if (key == settings.Mode) return;
            settings.Set("mode", key);
            AddLog(L.T("Giriş qaydası: ", "Access mode: ") + ModeText(key));
            if (key != AppInfo.ModeAsk && !settings.HasPassword) AskPassword();
            RefreshState();
        }

        void AskPassword()
        {
            using var f = new PasswordForm();
            if (f.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(f.Password))
            {
                settings.SetPassword(f.Password);
                AddLog(L.T("Yeni şifrə yadda saxlandı.", "New password saved."));
            }
            RefreshState();
        }

        // ------------------------------------------------ host
        void StartHost()
        {
            hostError = null;
            if (!settings.HostEnabled)
            {
                RefreshState();
                return;
            }
            try
            {
                var h = new HostServer(settings.ForHost, this, settings.Port);
                h.Start();
                host = h;
                AddLog(L.T($"Qoşulmalar {settings.Port} portunda gözlənilir.", $"Waiting for connections on port {settings.Port}."));
            }
            catch (SocketException ex)
            {
                host = null;
                hostError = ex.SocketErrorCode == SocketError.AddressAlreadyInUse || ex.SocketErrorCode == SocketError.AccessDenied
                    ? L.T($"Port {settings.Port} açıla bilmədi — SamirBeam-ın başqa nüsxəsi (köhnə versiya) və ya başqa proqram (VNC) onu tutub.",
                          $"Port {settings.Port} couldn't be opened — another copy of SamirBeam (an old version) or another program (VNC) holds it.")
                    : L.T($"Port {settings.Port} açıla bilmədi: ", $"Port {settings.Port} couldn't be opened: ") + ex.Message;
                Log.Error("host start: " + ex.Message);
                AddLog(hostError);
            }
            catch (Exception ex)
            {
                host = null;
                hostError = ex.Message;
                Log.Error("host start: " + ex);
                AddLog(hostError);
            }
            RefreshState();
        }

        void RestartHost()
        {
            try { host?.Stop(); } catch { }
            host = null;
            sessionText = null;
            StartHost();
        }

        // ------------------------------------------------ IHostCallbacks (called on network threads)
        public void SessionStarted(string name, string ip) => SafeInvoke(() =>
        {
            sessionText = L.T("Qoşulub: ", "Connected: ") + $"{name} ({ip})";
            RefreshState();
            try
            {
                tray.ShowBalloonTip(3000, AppInfo.Name, L.T($"{name} bu kompüterə qoşuldu.", $"{name} connected to this computer."), ToolTipIcon.Info);
            }
            catch { }
        });

        public void SessionEnded(string name) => SafeInvoke(() =>
        {
            sessionText = null;
            RefreshState();
        });

        public bool AskApproval(string name, string ip)
        {
            using var done = new ManualResetEventSlim(false);
            bool result = false;
            SafeInvoke(() =>
            {
                try
                {
                    var f = new ApproveForm(name, ip, ok =>
                    {
                        result = ok;
                        try { done.Set(); } catch { }
                    });
                    f.FormClosed += (s, e) => f.Dispose();
                    f.Show();
                    f.Activate();
                    try
                    {
                        tray.ShowBalloonTip(5000, AppInfo.Name, L.T($"{name} qoşulmaq istəyir.", $"{name} wants to connect."), ToolTipIcon.Info);
                    }
                    catch { }
                }
                catch (Exception ex)
                {
                    Log.Error("approval window: " + ex);
                    try { done.Set(); } catch { }
                }
            });
            done.Wait(TimeSpan.FromSeconds(45));
            return result;
        }

        public void Clipboard(string text) => SafeInvoke(() =>
        {
            if (!settings.Clipboard || string.IsNullOrEmpty(text) || text == lastClip) return;
            lastClip = text;
            try { System.Windows.Forms.Clipboard.SetText(text); }
            catch (Exception ex) { Log.Error("clipboard set: " + ex.Message); }
        });

        public void FilesReceived(string folder, int count, List<string> errors) => SafeInvoke(() =>
        {
            AddLog(L.T($"{count} fayl qəbul edildi → {folder}", $"{count} file(s) received → {folder}"));
            foreach (var e in errors.Take(5)) AddLog("⚠ " + e);
            try
            {
                tray.ShowBalloonTip(3000, AppInfo.Name, L.T($"{count} fayl qəbul edildi.", $"{count} file(s) received."), ToolTipIcon.Info);
            }
            catch { }
        });

        void IHostCallbacks.Log(string msg) => SafeInvoke(() => AddLog(msg));

        // ------------------------------------------------ clipboard watching (this computer → the connected viewer)
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { Native.AddClipboardFormatListener(Handle); } catch { }
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            try { Native.RemoveClipboardFormatListener(Handle); } catch { }
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_CLIPBOARDUPDATE)
            {
                OnLocalClipboard();
            }
            base.WndProc(ref m);
        }

        void OnLocalClipboard()
        {
            if (!settings.Clipboard || host == null || host.ActiveName == null) return;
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
                    Thread.Sleep(30);           // another program holds the clipboard for a moment
                }
            }
            if (string.IsNullOrEmpty(text) || text == lastClip || text.Length > AppInfo.ClipboardMax) return;
            lastClip = text;
            var h = host;
            ThreadPool.QueueUserWorkItem(_ => h?.PushClipboard(text));
        }

        // ------------------------------------------------ close / exit
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing && settings.TrayOnClose)
            {
                e.Cancel = true;
                Hide();
                if (!trayHintShown)
                {
                    trayHintShown = true;
                    try
                    {
                        tray.ShowBalloonTip(3000, AppInfo.Name,
                            L.T("SamirBeam saatın yanında işləməyə davam edir.", "SamirBeam keeps running next to the clock."), ToolTipIcon.Info);
                    }
                    catch { }
                }
                return;
            }
            base.OnFormClosing(e);
            try { host?.Stop(); } catch { }
            tray.Visible = false;
        }

        void ExitApp()
        {
            reallyExit = true;
            allowShow = true;
            Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tray.Dispose();
                trayMenu.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
