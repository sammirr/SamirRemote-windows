// Dialog windows — the same set and texts as ui_dialogs.py: text / address input, connection password,
// set password, "Allow / Deny", the red "someone is controlling" strip, toasts, Settings, Android phone, USB setup.
namespace SamirBeam
{
    static class Ask
    {
        /// <summary>One-line text input. null = cancelled.</summary>
        public static string Text(Form parent, string title, string prompt, string initial = "", bool password = false)
        {
            using var w = new TextDialog(title, prompt, initial, password);
            T.Center(w, parent);
            return w.ShowDialog(parent) == DialogResult.OK ? w.Value : null;
        }

        /// <summary>Address (IP or IP:port). null = cancelled or invalid (an error was shown).</summary>
        public static (string Host, int Port)? Address(Form parent, string title, string initial = "")
        {
            var v = Text(parent, title, L.T("Ünvan (IP və ya IP:port):", "Address (IP or IP:port):"), initial);
            if (v == null) return null;
            try { return Fmt.ParseAddress(v); }
            catch (FormatException)
            {
                Error(parent, L.T("Ünvan düzgün deyil.", "The address is invalid."));
                return null;
            }
        }

        /// <summary>The window a message box must belong to: an open modal dialog (e.g. Settings) if there is one,
        /// otherwise the active window, otherwise the given one. A message box owned by a window that sits BEHIND
        /// an open dialog stays invisible while every window of the app is disabled → the app looks frozen.</summary>
        static IWin32Window Own(IWin32Window parent)
        {
            try
            {
                for (int i = Application.OpenForms.Count - 1; i >= 0; i--)
                {
                    var f = Application.OpenForms[i];
                    if (f != null && !f.IsDisposed && f.Visible && f.Modal) return f;
                }
                var a = Form.ActiveForm;
                if (a != null && !a.IsDisposed && a.Visible) return a;
                if (parent is Form pf && (pf.IsDisposed || !pf.Visible)) return null;
            }
            catch { }
            return parent;
        }

        static DialogResult Box(IWin32Window parent, string text, MessageBoxButtons b, MessageBoxIcon i)
        {
            var owner = Own(parent);
            return owner != null ? MessageBox.Show(owner, text, AppInfo.Name, b, i)
                                 : MessageBox.Show(text, AppInfo.Name, b, i, MessageBoxDefaultButton.Button1, MessageBoxOptions.DefaultDesktopOnly);
        }

        public static bool YesNo(IWin32Window parent, string text) =>
            Box(parent, text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

        public static void Info(IWin32Window parent, string text) => Box(parent, text, MessageBoxButtons.OK, MessageBoxIcon.Information);

        public static void Warn(IWin32Window parent, string text) => Box(parent, text, MessageBoxButtons.OK, MessageBoxIcon.Warning);

        public static void Error(IWin32Window parent, string text) => Box(parent, text, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    sealed class TextDialog : DarkDialog
    {
        readonly TextBox e;
        public string Value;

        public TextDialog(string title, string prompt, string initial, bool password) : base(title)
        {
            var lbl = T.Label(prompt);
            lbl.Margin = new Padding(0, 0, 0, T.D(10));
            Body.Controls.Add(lbl);
            e = T.Entry(32, password);
            e.Text = initial ?? "";
            Body.Controls.Add(e);
            var row = ButtonRow(T.Button(L.T("Yadda saxla", "Save"), Ok), T.Button(L.T("Ləğv et", "Cancel"), Close, "dark"));
            Body.Controls.Add(row);
            StretchRow(row);
            e.KeyDown += (s, ev) =>
            {
                if (ev.KeyCode == Keys.Enter)
                {
                    ev.SuppressKeyPress = true;
                    Ok();
                }
            };
            Shown += (s, ev) =>
            {
                e.Focus();
                e.SelectAll();
            };
        }

        void Ok()
        {
            Value = e.Text;
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    /// <summary>Password of the remote computer (with "Remember password").</summary>
    sealed class PasswordDialog : DarkDialog
    {
        readonly TextBox e;
        readonly CheckBox remember, trust;
        public string Password;
        public bool Remember, Trust;

        /// <summary>canTrust: the other side supports trusted devices → offer "remember this device".</summary>
        public PasswordDialog(string target, string error, bool canTrust = false) : base(AppInfo.Name)
        {
            TopMost = true;                       // may open while the main window is hidden next to the clock
            var h = T.Label($"{target} — " + L.T("qoşulma", "connect"), 12, true);
            h.Margin = new Padding(0, 0, 0, T.D(6));
            Body.Controls.Add(h);
            if (!string.IsNullOrEmpty(error)) Body.Controls.Add(T.Label(error, 10, false, T.Accent));
            var l = T.Label(L.T("Qarşı kompüterin şifrəsi:", "Password of the other computer:"), 9, false, T.Muted);
            l.Margin = new Padding(0, T.D(6), 0, T.D(2));
            Body.Controls.Add(l);
            e = T.Entry(30, true, 12);
            e.Margin = new Padding(0, 0, 0, T.D(8));
            Body.Controls.Add(e);
            remember = T.Check(L.T("Şifrəni yadda saxla", "Remember password"), false);
            Body.Controls.Add(remember);
            if (canTrust)
            {
                trust = T.Check(L.T("Bu cihaza etibar etsin (növbəti dəfə şifrəsiz qoşul)",
                                    "Trust this device there (connect without a password next time)"), false);
                trust.Margin = new Padding(0, T.D(4), 0, 0);
                Body.Controls.Add(trust);
            }
            var row = ButtonRow(T.Button(L.T("Qoşul", "Connect"), Ok), T.Button(L.T("Ləğv et", "Cancel"), Close, "dark"));
            Body.Controls.Add(row);
            StretchRow(row);
            e.KeyDown += (s, ev) =>
            {
                if (ev.KeyCode == Keys.Enter)
                {
                    ev.SuppressKeyPress = true;
                    Ok();
                }
            };
            Shown += (s, ev) => e.Focus();
        }

        void Ok()
        {
            if (e.Text.Length == 0) return;
            Password = e.Text;
            Remember = remember.Checked;
            Trust = trust != null && trust.Checked;
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    /// <summary>Set the password for connecting to this computer (at least 8 characters, typed twice).</summary>
    sealed class SetPasswordDialog : DarkDialog
    {
        readonly TextBox e1, e2;
        readonly Label err;
        public string Value;

        public static string Run(Form parent)
        {
            using var d = new SetPasswordDialog();
            T.Center(d, parent);
            return d.ShowDialog(parent) == DialogResult.OK ? d.Value : null;
        }

        SetPasswordDialog() : base(L.T("Şifrə təyin et", "Set password"))
        {
            Body.Controls.Add(T.Label(L.T("Bu kompüterə qoşulmaq üçün şifrə", "Password for connecting to this computer"), 12, true));
            var hint = T.Label(L.T("Ən az 8 simvol. Bu şifrəni yalnız özün bil.", "At least 8 characters. Keep this password to yourself."), 9, false, T.Muted);
            hint.Margin = new Padding(0, T.D(4), 0, 0);
            Body.Controls.Add(hint);
            var l1 = T.Label(L.T("Yeni şifrə:", "New password:"), 9, false, T.Muted);
            l1.Margin = new Padding(0, T.D(10), 0, 0);
            Body.Controls.Add(l1);
            e1 = T.Entry(30, true);
            Body.Controls.Add(e1);
            var l2 = T.Label(L.T("Təkrar:", "Repeat:"), 9, false, T.Muted);
            l2.Margin = new Padding(0, T.D(8), 0, 0);
            Body.Controls.Add(l2);
            e2 = T.Entry(30, true);
            Body.Controls.Add(e2);
            err = T.Label("", 9, false, T.Accent);
            err.Margin = new Padding(0, T.D(6), 0, 0);
            Body.Controls.Add(err);
            var row = ButtonRow(T.Button(L.T("Yadda saxla", "Save"), Ok), T.Button(L.T("Ləğv et", "Cancel"), Close, "dark"));
            Body.Controls.Add(row);
            StretchRow(row);
            e1.KeyDown += (s, ev) =>
            {
                if (ev.KeyCode == Keys.Enter)
                {
                    ev.SuppressKeyPress = true;
                    e2.Focus();
                }
            };
            e2.KeyDown += (s, ev) =>
            {
                if (ev.KeyCode == Keys.Enter)
                {
                    ev.SuppressKeyPress = true;
                    Ok();
                }
            };
            Shown += (s, ev) => e1.Focus();
        }

        void Ok()
        {
            if (e1.Text.Length < 8) err.Text = L.T("Şifrə ən az 8 simvol olmalıdır.", "The password must be at least 8 characters.");
            else if (e1.Text != e2.Text) err.Text = L.T("Şifrələr eyni deyil.", "The passwords don't match.");
            else
            {
                Value = e1.Text;
                DialogResult = DialogResult.OK;
                Close();
            }
        }
    }

    /// <summary>"Allow / Deny" for an incoming connection (denied after 30 s).</summary>
    sealed class ApprovalDialog : DarkDialog
    {
        public const int Timeout = 30;
        readonly Action<bool, bool> onResult;     // (allowed, trust this device)
        readonly Label timer;
        readonly CheckBox trustBox;
        readonly System.Windows.Forms.Timer tick;
        int left = Timeout;
        bool done;

        public ApprovalDialog(string name, string ip, bool canTrust, Action<bool, bool> onResult)
            : base($"{AppInfo.Name} — " + L.T("qoşulma istəyi", "connection request"))
        {
            this.onResult = onResult;
            ShowInTaskbar = true;
            TopMost = true;                       // must be seen even over a full-screen app
            Body.Padding = new Padding(T.D(24), T.D(16), T.D(24), T.D(16));
            Body.Controls.Add(T.Label(L.T("🔔  Qoşulma istəyi", "🔔  Connection request"), 13, true));
            var n = T.Label($"{name}  ({ip})", 11);
            n.Margin = new Padding(0, T.D(6), 0, 0);
            Body.Controls.Add(n);
            var m = T.Label(L.T("bu kompüteri uzaqdan idarə etmək istəyir.", "wants to control this computer remotely."), 10, false, T.Muted);
            m.Margin = new Padding(0, T.D(2), 0, 0);
            Body.Controls.Add(m);
            timer = T.Label("", 9, false, T.Muted);
            timer.Margin = new Padding(0, T.D(8), 0, 0);
            Body.Controls.Add(timer);
            if (canTrust)
            {
                trustBox = T.Check(L.T("Bu cihaza etibar et (növbəti dəfə şifrəsiz və icazəsiz qoşulsun)",
                                       "Trust this device (next time it connects without password or approval)"), false);
                trustBox.Margin = new Padding(0, T.D(10), 0, 0);
                Body.Controls.Add(trustBox);
            }
            var row = ButtonRow(T.Button(L.T("İcazə ver", "Allow"), () => Finish(true), "green"),
                                T.Button(L.T("Rədd et", "Deny"), () => Finish(false)));
            Body.Controls.Add(row);
            StretchRow(row);
            tick = new System.Windows.Forms.Timer { Interval = 1000 };
            tick.Tick += (s, e) => Tick();
            FormClosing += (s, e) => Finish(false);
            Shown += (s, e) =>
            {
                Activate();
                try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
                Tick();
                tick.Start();
            };
        }

        void Tick()
        {
            if (done) return;
            if (left <= 0)
            {
                Finish(false);
                return;
            }
            timer.Text = L.T($"{left} saniyə ərzində cavab verilməsə, rədd ediləcək.", $"Will be denied if not answered within {left} seconds.");
            left--;
        }

        void Finish(bool ok)
        {
            if (done) return;
            done = true;
            tick.Stop();
            bool trust = false;
            try { trust = ok && trustBox != null && trustBox.Checked; } catch { }
            try { onResult(ok, trust); } catch { }
            try
            {
                BeginInvoke(new Action(() =>
                {
                    try { Close(); Dispose(); } catch { }
                }));
            }
            catch { }
        }
    }

    /// <summary>The strip at the top of the screen while someone controls this computer (slides in).</summary>
    sealed class ActiveBanner : Form
    {
        readonly System.Windows.Forms.Timer keepTop, slide;
        int step;
        readonly int targetY, hgt;

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00000008 | 0x00000080;     // WS_EX_TOPMOST | WS_EX_TOOLWINDOW (not in Alt+Tab)
                return cp;
            }
        }

        public ActiveBanner(string name, Action onKick, bool animate)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            // on top through WS_EX_TOPMOST in CreateParams only — "TopMost = true" would activate the window
            // when shown (ShowWithoutActivation is ignored then) and steal the keyboard focus
            StartPosition = FormStartPosition.Manual;
            BackColor = T.Accent;
            Opacity = 0.95;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            var row = T.Row(T.Accent);
            row.Padding = new Padding(T.D(2));
            var lbl = new Label
            {
                Text = $"●  {name} " + L.T("bu kompüteri uzaqdan idarə edir", "is controlling this computer"),
                AutoSize = true, Font = T.F(10, true), ForeColor = T.AccentDark, BackColor = T.Accent,
                Padding = new Padding(T.D(12), T.D(6), T.D(12), T.D(6)), UseMnemonic = false,
            };
            row.Controls.Add(lbl);
            var kick = T.Button(L.T("Bağlantını kəs", "Disconnect"), onKick, "red", 9, true, 10, 4);
            kick.Margin = new Padding(T.D(4), T.D(4), T.D(6), T.D(4));
            row.Controls.Add(kick);
            Controls.Add(row);
            var size = row.GetPreferredSize(Size.Empty);
            ClientSize = size;
            var wa = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            int x = wa.X + (wa.Width - size.Width) / 2;
            hgt = size.Height;
            targetY = wa.Y;
            Location = new Point(x, animate && Fx.AnimOn ? targetY - hgt : targetY);
            slide = new System.Windows.Forms.Timer { Interval = 16 };
            slide.Tick += (s, e) =>
            {
                step++;
                double k = Math.Min(1.0, step / 14.0);
                double ev = 1 - Math.Pow(1 - k, 3);
                Top = (int)(targetY - hgt + hgt * ev);
                if (k >= 1.0) slide.Stop();
            };
            keepTop = new System.Windows.Forms.Timer { Interval = 3000 };
            keepTop.Tick += (s, e) =>
            {
                // NOT "TopMost = false; TopMost = true": that activates the banner every 3 s and takes the
                // keyboard focus away (typing a password in Settings jumped out of the box)
                try { if (IsHandleCreated && Visible) Native.KeepOnTop(Handle); } catch { }
            };
            Shown += (s, e) =>
            {
                if (animate && Fx.AnimOn) slide.Start();
                keepTop.Start();
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                slide.Dispose();
                keepTop.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Small notification in the bottom-right corner (stacks upwards).</summary>
    sealed class Toast : Form
    {
        static readonly List<Toast> Active = new List<Toast>();
        readonly System.Windows.Forms.Timer life;

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00000008 | 0x00000080;
                return cp;
            }
        }

        public Toast(string title, string text, string actionText = null, Action action = null, int seconds = 7)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            // on top through WS_EX_TOPMOST in CreateParams only — "TopMost = true" would activate the window
            // when shown (ShowWithoutActivation is ignored then) and steal the keyboard focus
            StartPosition = FormStartPosition.Manual;
            BackColor = T.Border;
            Padding = new Padding(1);
            var body = T.Stack(T.Panel, new Padding(T.D(14), T.D(8), T.D(14), T.D(10)));
            body.Dock = DockStyle.Fill;
            body.Controls.Add(T.Label(title, 10, true));
            var t = T.Label(text, 9, false, T.Muted);
            t.MaximumSize = new Size(T.D(320), 0);
            t.Margin = new Padding(0, T.D(4), 0, 0);
            body.Controls.Add(t);
            var row = T.Row(T.Panel);
            row.Margin = new Padding(0, T.D(10), 0, 0);
            if (action != null)
            {
                var a = T.Button(actionText, () =>
                {
                    try { action(); } catch { }
                    Close();
                }, "accent", 9, true, 10, 4);
                a.Margin = new Padding(0, 0, T.D(8), 0);
                row.Controls.Add(a);
            }
            row.Controls.Add(T.Button(L.T("Bağla", "Close"), Close, "dark", 9, false, 10, 4));
            body.Controls.Add(row);
            Controls.Add(body);
            var pref = body.GetPreferredSize(Size.Empty);
            ClientSize = new Size(Math.Max(pref.Width, T.D(260)) + 2, pref.Height + 2);
            life = new System.Windows.Forms.Timer { Interval = seconds * 1000 };
            life.Tick += (s, e) => Close();
            Active.Add(this);
            Place();
            life.Start();
            FormClosed += (s, e) =>
            {
                Active.Remove(this);
                life.Stop();
                Place();
            };
        }

        static void Place()
        {
            var wa = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
            int y = wa.Bottom - T.D(12);
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                var t = Active[i];
                if (t.IsDisposed) continue;
                y -= t.Height + T.D(10);
                t.Location = new Point(wa.Right - t.Width - T.D(20), y);
            }
        }

        /// <summary>Shows a toast (on the UI thread).</summary>
        public static void Pop(string title, string text, string actionText = null, Action action = null, int seconds = 7)
        {
            try { new Toast(title, text, actionText, action, seconds).Show(); }
            catch (Exception ex) { Log.Error("toast: " + ex.Message); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) life.Dispose();
            base.Dispose(disposing);
        }
    }

    // ---------------------------------------------------------------- trusted devices
    /// <summary>The devices that connect to THIS computer without password/approval, and the options for them.
    /// Every change is saved at once.</summary>
    sealed class TrustedDialog : DarkDialog
    {
        readonly Settings st;
        readonly FlowLayoutPanel list;
        readonly CheckBox enabled, skipAsk;
        readonly ComboBox days;
        static readonly int[] DayValues = { 0, 30, 90 };

        public static void Run(Form parent, Settings st)
        {
            using var d = new TrustedDialog(st);
            T.Center(d, parent);
            d.ShowDialog(parent);
        }

        TrustedDialog(Settings st) : base($"{AppInfo.Name} — " + L.T("Etibarlı cihazlar", "Trusted devices"))
        {
            this.st = st;
            Body.Controls.Add(T.Label(L.T("Etibarlı cihazlar", "Trusted devices"), 14, true));
            var info = T.Label(L.T("Etibarlı cihaz bu kompüterə şifrə yazmadan qoşulur. Cihaz bu siyahıya iki yolla düşür:\n" +
                                   "• \"İcazə ver\" pəncərəsində \"Bu cihaza etibar et\" işarələnəndə;\n" +
                                   "• qarşı tərəf şifrəni düz yazıb \"Bu cihaza etibar etsin\" seçəndə.\n" +
                                   "Hər cihazın öz gizli açarı var — şifrə yadda saxlanmır. Sildiyin cihaz yenə şifrə soruşur.",
                                   "A trusted device connects to this computer without typing the password. A device gets on this list:\n" +
                                   "• when \"Trust this device\" is ticked in the \"Allow\" window;\n" +
                                   "• when the other side types the right password and chooses \"Trust this device\".\n" +
                                   "Every device has its own secret key — no password is stored. A removed device asks for the password again."),
                               9, false, T.Muted);
            info.MaximumSize = new Size(T.D(540), 0);
            info.Margin = new Padding(0, T.D(4), 0, T.D(8));
            Body.Controls.Add(info);

            enabled = T.Check(L.T("Etibarlı cihazlara icazə ver (şifrəsiz qoşulsunlar)", "Allow trusted devices (they connect without the password)"),
                              st.TrustEnabled);
            Body.Controls.Add(enabled);
            skipAsk = T.Check(L.T("\"İcazə ver\" də soruşulmasın (qayda \"təsdiq\" olanda belə)",
                                  "Don't ask \"Allow\" either (even when the mode includes approval)"), st.TrustSkipAsk);
            Body.Controls.Add(skipAsk);

            var drow = T.Row(T.Panel);
            drow.Margin = new Padding(0, T.D(6), 0, 0);
            var dl = T.Label(L.T("Etibar müddəti:", "Trust lasts:"), 9, false, T.Muted);
            dl.Margin = new Padding(0, T.D(5), T.D(8), 0);
            drow.Controls.Add(dl);
            days = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = T.Card, ForeColor = T.Text,
                Font = T.F(9.5f), Width = T.D(170),
            };
            days.Items.AddRange(new object[] { L.T("Heç vaxt bitməsin", "Never expires"), L.T("30 gün", "30 days"), L.T("90 gün", "90 days") });
            int cur = Array.IndexOf(DayValues, st.TrustDays);
            days.SelectedIndex = cur < 0 ? 0 : cur;
            drow.Controls.Add(days);
            Body.Controls.Add(drow);
            var dnote = T.Label(L.T("Müddət cihazın əlavə edildiyi gündən sayılır.", "Counted from the day the device was added."), 8.5f, false, T.Muted);
            dnote.Margin = new Padding(0, T.D(2), 0, 0);
            Body.Controls.Add(dnote);
            skipAsk.Enabled = days.Enabled = enabled.Checked;

            var lh = T.Label(L.T("Siyahı:", "List:"), 9, false, T.Muted);
            lh.Margin = new Padding(0, T.D(12), 0, T.D(4));
            Body.Controls.Add(lh);
            list = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = T.Card,
                Width = T.D(540), Height = T.D(60), Padding = new Padding(T.D(6)),
            };
            Body.Controls.Add(list);

            var row = ButtonRow(T.Button(L.T("Bağla", "Close"), Close),
                                T.Button(L.T("Hamısını sil", "Remove all"), RemoveAll, "dark"));
            Body.Controls.Add(row);
            StretchRow(row);

            // handlers last — every field exists now
            enabled.CheckedChanged += (s, e) =>
            {
                st.Set("trust_enabled", enabled.Checked);
                skipAsk.Enabled = days.Enabled = enabled.Checked;
            };
            skipAsk.CheckedChanged += (s, e) => st.Set("trust_skip_ask", skipAsk.Checked);
            days.SelectedIndexChanged += (s, e) =>
            {
                if (days.SelectedIndex >= 0) st.Set("trust_days", DayValues[days.SelectedIndex]);
                Fill();
            };
            st.Trust.Changed += OnStoreChanged;
            FormClosed += (s, e) => st.Trust.Changed -= OnStoreChanged;
            Fill();
        }

        void OnStoreChanged()
        {
            // the store can change from a network thread (a device was just added)
            try
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => { if (!IsDisposed) Fill(); }));
            }
            catch { }
        }

        void Fill()
        {
            list.SuspendLayout();
            foreach (Control c in list.Controls.Cast<Control>().ToList())
            {
                list.Controls.Remove(c);
                c.Dispose();
            }
            var items = st.Trust.List();
            int rowH = T.D(46);
            if (items.Count == 0)
            {
                var none = T.Label(L.T("Hələ etibarlı cihaz yoxdur.", "No trusted devices yet."), 9.5f, false, T.Muted, T.Card);
                none.Margin = new Padding(T.D(4), T.D(8), 0, 0);
                list.Controls.Add(none);
            }
            int trustDays = st.TrustDays;
            foreach (var d in items)
            {
                var r = new Panel { Width = T.D(510), Height = rowH, BackColor = T.Card, Margin = new Padding(0, 0, 0, T.D(2)) };
                var icon = d.Kind == "phone" ? "📱" : "🖥";
                var title = T.Label($"{icon}  {d.Name}", 10, true, T.Text, T.Card);
                title.AutoSize = false;
                title.AutoEllipsis = true;
                title.Location = new Point(T.D(4), T.D(3));
                title.Size = new Size(T.D(400), T.D(20));
                string exp;
                if (TrustStore.Expired(d, trustDays)) exp = L.T("müddəti bitib", "expired");
                else if (trustDays > 0)
                {
                    int left = Math.Max(1, (int)Math.Ceiling((d.Added + trustDays * 86400.0 - Fmt.UnixNow()) / 86400.0));
                    exp = L.T($"{left} gün qalıb", $"{left} days left");
                }
                else exp = L.T("müddətsiz", "no expiry");
                var sub = T.Label((string.IsNullOrEmpty(d.Ip) ? "" : d.Ip + "  ·  ") + L.T("son qoşulma: ", "last connected: ") + Fmt.Ago(d.Last) +
                                  "  ·  " + exp, 8.5f, false, T.Muted, T.Card);
                sub.AutoSize = false;
                sub.AutoEllipsis = true;
                sub.Location = new Point(T.D(4), T.D(24));
                sub.Size = new Size(T.D(400), T.D(18));
                var id = d.Id;
                var name = d.Name;
                var del = T.Button(L.T("Sil", "Remove"), () =>
                {
                    if (Ask.YesNo(this, L.T($"\"{name}\" etibarlı cihazlardan silinsin?\nNövbəti dəfə şifrə soruşulacaq.",
                                            $"Remove \"{name}\" from the trusted devices?\nIt will be asked for the password next time.")))
                        st.Trust.Remove(id);
                }, "red", 9, true, 10, 3);
                var ps = del.PreferredSize;
                del.Location = new Point(r.Width - ps.Width - T.D(6), Math.Max(0, (rowH - ps.Height) / 2));
                r.Controls.Add(title);
                r.Controls.Add(sub);
                r.Controls.Add(del);
                list.Controls.Add(r);
            }
            int shown = Math.Max(1, Math.Min(items.Count, 6));
            list.Height = shown * (rowH + T.D(2)) + T.D(14);
            list.ResumeLayout();
        }

        void RemoveAll()
        {
            if (st.Trust.Count == 0) return;
            if (Ask.YesNo(this, L.T("Bütün etibarlı cihazlar silinsin? Hamısı yenə şifrə soruşacaq.",
                                    "Remove all trusted devices? All of them will be asked for the password again.")))
                st.Trust.Clear();
        }
    }

    // ---------------------------------------------------------------- settings
    sealed class SettingsDialog : DarkDialog
    {
        readonly MainForm app;
        readonly TextBox name, port, inbox;
        readonly List<(string Key, RadioButton Rb)> modes = new List<(string, RadioButton)>();
        readonly Label pwState, trustState, contentTitle;
        readonly CheckBox autostart, tray, admin, fxSounds, fxAnim, autoUpdate;
        readonly Label adminDesc;
        System.Windows.Forms.Timer svcTimer;
        readonly TrackBar vol;
        readonly Label volLbl;
        readonly bool adminWas;
        readonly List<(Panel Item, Panel Bar, Label Lbl, Panel Page, string Title)> tabs = new List<(Panel, Panel, Label, Panel, string)>();

        /// <summary>>=0 → the opener should reopen Settings on this page (after a live theme/language change).</summary>
        public int ReopenPage = -1;

        // edits in flight, carried across a theme/language reopen so nothing typed is lost
        sealed class Pending
        {
            public string Name, Port, Inbox, Mode;
            public bool Autostart, Tray, Admin, FxSounds, FxAnim, AutoUpdate;
            public int Vol;
        }
        static Pending pending;

        // a round accent colour swatch with an optional selection ring
        sealed class Swatch : Control
        {
            readonly Color col; readonly bool sel; readonly Action pick;
            public Swatch(Color c, bool selected, Action onPick)
            {
                col = c; sel = selected; pick = onPick;
                Size = new Size(T.D(32), T.D(32)); Cursor = Cursors.Hand; BackColor = T.Panel;
                SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                Click += (o, e) => pick?.Invoke();
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(BackColor);
                int m = T.D(5);
                var r = new Rectangle(m, m, Width - 2 * m, Height - 2 * m);
                using (var b = new SolidBrush(col)) g.FillEllipse(b, r);
                if (sel)
                    using (var p = new Pen(T.Text, T.D(2)))
                        g.DrawEllipse(p, Rectangle.Inflate(r, T.D(3), T.D(3)));
            }
        }

        FlowLayoutPanel NewPage()
        {
            var p = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Visible = false,
                BackColor = T.Panel, Padding = new Padding(T.D(28), T.D(2), T.D(24), T.D(10)),
            };
            return p;
        }

        public SettingsDialog(MainForm app, int openPage = 0) : base($"{AppInfo.Name} — " + L.T("Ayarlar", "Settings"))
        {
            this.app = app;
            var s = app.Settings;

            int navW = T.D(210), rootW = T.D(900), rootH = T.D(590), footerH = T.D(64), pageTop = T.D(76);
            var root = new Panel { Size = new Size(rootW, rootH), BackColor = T.Panel, Margin = new Padding(0) };

            // ---- left navigation ----
            var nav = new Panel { Bounds = new Rectangle(0, 0, navW, rootH), BackColor = T.Bg };
            root.Controls.Add(nav);
            var navTitle = T.Label(L.T("⚙  Ayarlar", "⚙  Settings"), 15, true);
            navTitle.Location = new Point(T.D(20), T.D(22));
            nav.Controls.Add(navTitle);
            var verLbl = T.Label(AppInfo.Name + " · v" + AppInfo.Version, 8.5f, false, T.Muted);
            verLbl.Location = new Point(T.D(20), rootH - T.D(30));
            nav.Controls.Add(verLbl);

            // ---- right content ----
            var content = new Panel { Bounds = new Rectangle(navW, 0, rootW - navW, rootH), BackColor = T.Panel };
            root.Controls.Add(content);
            contentTitle = T.Label("", 17, true);
            contentTitle.Location = new Point(T.D(28), T.D(24));
            content.Controls.Add(contentTitle);
            var pagesHost = new Panel { Bounds = new Rectangle(0, pageTop, content.Width, rootH - pageTop - footerH), BackColor = T.Panel };
            content.Controls.Add(pagesHost);

            // ===== page: Ümumi =====
            var pGeneral = NewPage();
            pGeneral.Controls.Add(Sub(L.T("Bu kompüterin adı (qarşı tərəfdə görünür):", "This computer's name (shown on the other side):"), 2));
            name = T.Entry(34);
            name.Text = s.Str("name", "");
            pGeneral.Controls.Add(name);
            pGeneral.Controls.Add(Sub(L.T("Boş qoysan, IP ünvanı görünəcək.", "If left empty, the IP address is shown."), 8));

            // --- language ---
            pGeneral.Controls.Add(Sub(L.T("Dil / Language:", "Language:"), 16));
            var langRow = T.Row(T.Panel);
            langRow.Margin = new Padding(0, T.D(4), 0, 0);
            var azBtn = T.Button("Azərbaycan", () => ChangeLang("az"), L.Lang == "az" ? "accent" : "dark", 9, true, 12, 4);
            var enBtn = T.Button("English", () => ChangeLang("en"), L.Lang == "en" ? "accent" : "dark", 9, true, 12, 4);
            enBtn.Margin = new Padding(T.D(6), 0, 0, 0);
            langRow.Controls.Add(azBtn);
            langRow.Controls.Add(enBtn);
            pGeneral.Controls.Add(langRow);

            // ===== page: Uzaqdan giriş =====
            var pAccess = NewPage();
            pAccess.Controls.Add(Sub(L.T("Uzaqdan giriş qaydası:", "Remote access mode:"), 2));
            foreach (var key in Fmt.Modes)
            {
                var rb = T.Radio(Fmt.ModeText(key), s.Mode == key);
                modes.Add((key, rb));
                pAccess.Controls.Add(rb);
            }
            var pwRow = T.Row(T.Panel);
            pwRow.Margin = new Padding(0, T.D(12), 0, 0);
            pwState = T.Label("", 9);
            pwState.Margin = new Padding(0, T.D(4), T.D(16), 0);
            pwRow.Controls.Add(pwState);
            pwRow.Controls.Add(T.Button(L.T("Şifrəni dəyiş", "Change password"), ChangePw, "dark", 9, true, 10, 3));
            pAccess.Controls.Add(pwRow);
            RefreshPw();
            var trRow = T.Row(T.Panel);
            trRow.Margin = new Padding(0, T.D(10), 0, 0);
            trustState = T.Label("", 9);
            trustState.Margin = new Padding(0, T.D(4), T.D(16), 0);
            trRow.Controls.Add(trustState);
            trRow.Controls.Add(T.Button(L.T("Etibarlı cihazlar…", "Trusted devices…"), () =>
            {
                TrustedDialog.Run(this, app.Settings);
                RefreshTrust();
            }, "dark", 9, true, 10, 3));
            pAccess.Controls.Add(trRow);
            RefreshTrust();
            pAccess.Controls.Add(Sub("Port:", 12));
            port = T.Entry(8);
            port.Text = s.Port.ToString();
            pAccess.Controls.Add(port);

            // ===== page: Davranış =====
            var pBehavior = NewPage();
            autostart = T.Check(L.T("Windows açılanda avtomatik başla (gizli, saatın yanında)", "Start automatically with Windows (hidden, next to the clock)"),
                                Autostart.Get());
            tray = T.Check(L.T("Pəncərəni bağlayanda saatın yanına gizlət", "Hide next to the clock when the window is closed"), s.TrayOnClose);
            adminWas = app.AdminModeEnabled();
            admin = T.Check(L.T("Administrator rejimi (Task Manager və admin pəncərələri uzaqdan idarə olunsun)",
                                "Administrator mode (control Task Manager and admin windows remotely)"), adminWas);
            autostart.Margin = new Padding(0, T.D(2), 0, T.D(4));
            tray.Margin = new Padding(0, T.D(2), 0, T.D(4));
            admin.Margin = new Padding(0, T.D(8), 0, 0);
            pBehavior.Controls.Add(autostart);
            pBehavior.Controls.Add(tray);
            pBehavior.Controls.Add(admin);
            adminDesc = T.Label(AdminDescText(), 8, false, T.Muted);
            pBehavior.Controls.Add(adminDesc);
            // the UAC-service status is read without blocking; refresh it once the background connect settles
            if (adminWas)
            {
                svcTimer = new System.Windows.Forms.Timer { Interval = 900 };
                svcTimer.Tick += (o, e) => { adminDesc.Text = AdminDescText(); };
                svcTimer.Start();
                FormClosed += (o, e) => { try { svcTimer.Stop(); svcTimer.Dispose(); } catch { } };
            }

            // ===== page: Səs və effektlər =====
            var pSound = NewPage();
            fxSounds = T.Check(L.T("Səslər — \"Kosmik qapı\" (açılış, qoşuldu, qopdu, kimsə bu kompüterə qoşuldu)",
                                   "Sounds — \"Space door\" (start, connected, lost, someone connected to this computer)"), s.Bool("fx_sounds", true));
            fxSounds.Margin = new Padding(0, T.D(2), 0, T.D(6));
            fxAnim = T.Check(L.T("Animasiyalar (şüa)", "Animations (beam)"), s.Bool("fx_anim", true));
            pSound.Controls.Add(fxSounds);
            pSound.Controls.Add(fxAnim);
            var vrow = T.Row(T.Panel);
            vrow.Margin = new Padding(0, T.D(12), 0, 0);
            var vl = T.Label(L.T("Səs səviyyəsi", "Volume"), 9, false, T.Muted);
            vl.Margin = new Padding(0, T.D(8), T.D(8), 0);
            vrow.Controls.Add(vl);
            vol = new TrackBar
            {
                Minimum = 0, Maximum = 100, TickFrequency = 10, SmallChange = 5, LargeChange = 10,
                Value = Math.Max(0, Math.Min(100, s.Int("fx_volume", 70))), Width = T.D(260), BackColor = T.Panel,
                TickStyle = TickStyle.None,
            };
            vrow.Controls.Add(vol);
            volLbl = T.Label(vol.Value.ToString(), 9, false, T.Text);
            volLbl.Margin = new Padding(T.D(6), T.D(8), 0, 0);
            vrow.Controls.Add(volLbl);
            vol.ValueChanged += (o, e) => volLbl.Text = vol.Value.ToString();
            vol.MouseUp += (o, e) => TestSound();
            vol.KeyUp += (o, e) => TestSound();
            pSound.Controls.Add(vrow);

            // ===== page: Fayllar =====
            var pFiles = NewPage();
            pFiles.Controls.Add(Sub(L.T("Gələn fayllar qovluğu:", "Incoming files folder:"), 2));
            var inRow = T.Row(T.Panel);
            inbox = T.Entry(40, false, 9);
            inbox.Text = s.Inbox;
            inRow.Controls.Add(inbox);
            var pick = T.Button(L.T("Seç…", "Choose…"), PickInbox, "dark", 9, false, 8, 3);
            pick.Margin = new Padding(T.D(6), 0, 0, 0);
            inRow.Controls.Add(pick);
            pFiles.Controls.Add(inRow);
            pFiles.Controls.Add(Sub(L.T("Qarşı tərəfdən göndərilən fayllar bura yığılır.", "Files sent from the other side are collected here."), 8));

            // ===== page: Yeniləmə =====
            var pUpdate = NewPage();
            var urow = T.Row(T.Panel);
            var vlbl = T.Label(L.T("Versiya: ", "Version: ") + AppInfo.Version, 11, true);
            vlbl.Margin = new Padding(0, T.D(4), T.D(14), 0);
            urow.Controls.Add(vlbl);
            urow.Controls.Add(T.Button(L.T("Yeniləmələri yoxla", "Check for updates"), () => app.CheckUpdates(true), "dark", 9, true, 10, 3));
            pUpdate.Controls.Add(urow);
            autoUpdate = T.Check(L.T("Yeni versiya çıxan kimi avtomatik yenilə (heç kim qoşulu olmayanda)",
                                     "Update automatically as soon as a new version is out (when no one is connected)"), s.Bool("auto_update", true));
            autoUpdate.Margin = new Padding(0, T.D(12), 0, 0);
            pUpdate.Controls.Add(autoUpdate);

            // ===== page: Görünüş (theme) =====
            var pTheme = NewPage();
            pTheme.Controls.Add(Sub(L.T("Tema modu:", "Theme mode:"), 2));
            var modeRow = T.Row(T.Panel);
            modeRow.Margin = new Padding(0, T.D(4), 0, 0);
            var mn = L.Lang == "az" ? T.ModeNames : T.ModeNamesEn;
            for (int i = 0; i < mn.Length; i++)
            {
                int mi = i;
                var mb = T.Button(mn[i], () => ChangeTheme(mi, T.AccentIndex), T.ThemeMode == i ? "accent" : "dark", 9, true, 12, 4);
                mb.Margin = new Padding(i == 0 ? 0 : T.D(6), 0, 0, 0);
                modeRow.Controls.Add(mb);
            }
            pTheme.Controls.Add(modeRow);

            pTheme.Controls.Add(Sub(L.T("Vurğu rəngi:", "Accent colour:"), 16));
            var accRow = T.Row(T.Panel);
            accRow.Margin = new Padding(0, T.D(4), 0, 0);
            for (int i = 0; i < T.AccentCount; i++)
            {
                int ai = i;
                var sw2 = new Swatch(T.AccentOf(i), T.AccentIndex == i, () => ChangeTheme(T.ThemeMode, ai));
                sw2.Margin = new Padding(0, 0, T.D(10), 0);
                accRow.Controls.Add(sw2);
            }
            pTheme.Controls.Add(accRow);
            pTheme.Controls.Add(Sub(L.T("Rəngə və ya moda toxunan kimi bütün proqram dərhal dəyişir.",
                                        "The whole app changes instantly when you pick a colour or mode."), 14));

            // register pages + nav items
            var defs = new (string Title, Panel Page)[]
            {
                (L.T("Ümumi", "General"), pGeneral),
                (L.T("Görünüş", "Appearance"), pTheme),
                (L.T("Uzaqdan giriş", "Remote access"), pAccess),
                (L.T("Davranış", "Behavior"), pBehavior),
                (L.T("Səs və effektlər", "Sound & effects"), pSound),
                (L.T("Fayllar", "Files"), pFiles),
                (L.T("Yeniləmə", "Updates"), pUpdate),
            };
            int navY = T.D(70);
            for (int i = 0; i < defs.Length; i++)
            {
                var page = defs[i].Page;
                page.Dock = DockStyle.Fill;
                pagesHost.Controls.Add(page);
                var it = new Panel { Bounds = new Rectangle(T.D(10), navY, navW - T.D(20), T.D(44)), BackColor = T.Bg, Cursor = Cursors.Hand };
                var bar = new Panel { Bounds = new Rectangle(0, T.D(9), T.D(4), T.D(26)), BackColor = T.Accent, Visible = false };
                it.Controls.Add(bar);
                var lb = T.Label(defs[i].Title, 10.5f, false, T.Muted, Color.Transparent);
                lb.Location = new Point(T.D(18), T.D(13));
                it.Controls.Add(lb);
                int idx = i;
                EventHandler go = (o, e) => Select(idx);
                it.Click += go; lb.Click += go; bar.Click += go;
                nav.Controls.Add(it);
                tabs.Add((it, bar, lb, page, defs[i].Title));
                navY += T.D(50);
            }

            // ---- footer ----
            var footer = new Panel { Bounds = new Rectangle(0, rootH - footerH, content.Width, footerH), BackColor = T.Panel };
            content.Controls.Add(footer);
            var fr = new FlowLayoutPanel
            {
                FlowDirection = FlowDirection.RightToLeft, WrapContents = false, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = T.Panel,
            };
            var save = T.Button(L.T("Yadda saxla", "Save"), Save);
            save.Margin = new Padding(T.D(8), 0, 0, 0);
            var cancel = T.Button(L.T("Ləğv et", "Cancel"), Close, "dark");
            cancel.Margin = new Padding(T.D(8), 0, 0, 0);
            fr.Controls.Add(save);
            fr.Controls.Add(cancel);
            footer.Controls.Add(fr);
            fr.Location = new Point(footer.Width - T.D(28) - fr.PreferredSize.Width, (footerH - fr.PreferredSize.Height) / 2);

            Body.Controls.Add(root);
            Select(Math.Max(0, Math.Min(tabs.Count - 1, openPage)));

            // restore any edits carried across a live theme/language reopen
            if (pending != null)
            {
                try
                {
                    name.Text = pending.Name; port.Text = pending.Port; inbox.Text = pending.Inbox;
                    foreach (var m in modes) m.Rb.Checked = (m.Key == pending.Mode);
                    autostart.Checked = pending.Autostart; tray.Checked = pending.Tray; admin.Checked = pending.Admin;
                    fxSounds.Checked = pending.FxSounds; fxAnim.Checked = pending.FxAnim; autoUpdate.Checked = pending.AutoUpdate;
                    vol.Value = Math.Max(0, Math.Min(100, pending.Vol));
                }
                catch { }
                pending = null;
            }
        }

        void CapturePending()
        {
            pending = new Pending
            {
                Name = name.Text, Port = port.Text, Inbox = inbox.Text,
                Mode = modes.FirstOrDefault(m => m.Rb.Checked).Key,
                Autostart = autostart.Checked, Tray = tray.Checked, Admin = admin.Checked,
                FxSounds = fxSounds.Checked, FxAnim = fxAnim.Checked, AutoUpdate = autoUpdate.Checked,
                Vol = vol.Value,
            };
        }

        // theme: index 1 in the nav list (Görünüş); language control lives on page 0 (Ümumi)
        void ChangeTheme(int mode, int acc)
        {
            if (mode == T.ThemeMode && acc == T.AccentIndex) return;
            CapturePending();
            app.ApplyThemeLive(mode, acc);
            ReopenPage = 1;
            Close();
        }

        void ChangeLang(string n)
        {
            n = n == "az" ? "az" : "en";
            if (n == L.Lang) return;
            CapturePending();
            app.SetLang(n);
            ReopenPage = 0;
            Close();
        }

        void Select(int idx)
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                bool on = i == idx;
                tabs[i].Item.BackColor = on ? T.CardHover : T.Bg;
                tabs[i].Bar.Visible = on;
                tabs[i].Lbl.ForeColor = on ? T.Text : T.Muted;
                tabs[i].Lbl.Font = T.F(10.5f, on);
                tabs[i].Page.Visible = on;
            }
            contentTitle.Text = tabs[idx].Title;
        }

        string AdminDescText()
        {
            int svc = !adminWas ? -1 : InputHelperLink.ConnectedNow ? 1 : 0;      // non-blocking; -1 = mode off
            return L.T("   Windows açılanda da admin kimi başlayır. UAC bir dəfə soruşur.\n   UAC \"Bəli/Xeyr\" pəncərəsi uzaqdan görünür və basılır." +
                       (svc == 1 ? "\n   ✓ UAC klik xidməti işləyir." : svc == 0 ? "\n   … UAC klik xidməti hələ qoşulmayıb." : ""),
                       "   Also starts as admin with Windows. UAC asks once.\n   The UAC \"Yes/No\" prompt is visible and clickable remotely." +
                       (svc == 1 ? "\n   ✓ UAC click service is running." : svc == 0 ? "\n   … UAC click service not connected yet." : ""));
        }

        static Label Sub(string text, int top)
        {
            var l = T.Label(text, 9, false, T.Muted);
            l.Margin = new Padding(0, T.D(top), 0, T.D(2));
            return l;
        }

        void RefreshTrust()
        {
            var st = app.Settings;
            int n = st.Trust.Count;
            trustState.Text = !st.TrustEnabled ? L.T("Etibarlı cihazlar: söndürülüb", "Trusted devices: off")
                                               : L.T($"Etibarlı cihazlar: {n}", $"Trusted devices: {n}");
            trustState.ForeColor = st.TrustEnabled && n > 0 ? T.Green : T.Muted;
        }

        void TestSound()
        {
            if (!fxSounds.Checked) return;
            app.Settings.Set("fx_volume", vol.Value);
            Fx.Play(Fx.CONNECTED, true);
        }

        void RefreshPw()
        {
            if (app.Settings.HasPassword)
            {
                pwState.Text = L.T("🔒 Şifrə təyin edilib", "🔒 Password is set");
                pwState.ForeColor = T.Green;
            }
            else
            {
                pwState.Text = L.T("⚠ Şifrə hələ təyin edilməyib", "⚠ No password set yet");
                pwState.ForeColor = T.Orange;
            }
        }

        void ChangePw()
        {
            var pw = SetPasswordDialog.Run(this);
            if (pw != null)
            {
                app.Settings.SetPassword(pw);
                RefreshPw();
                app.UpdateHostPanel();
            }
        }

        void PickInbox()
        {
            using var d = new FolderBrowserDialog { SelectedPath = inbox.Text, UseDescriptionForTitle = true,
                                                    Description = L.T("Gələn fayllar qovluğu", "Incoming files folder") };
            if (d.ShowDialog(this) == DialogResult.OK) inbox.Text = d.SelectedPath;
        }

        void Save()
        {
            if (!int.TryParse(port.Text.Trim(), out int p) || p <= 0 || p >= 65536)
            {
                Ask.Error(this, L.T("Port 1–65535 arası rəqəm olmalıdır.", "The port must be a number between 1 and 65535."));
                return;
            }
            var mode = modes.FirstOrDefault(m => m.Rb.Checked).Key ?? AppInfo.ModePassword;
            if (mode != AppInfo.ModeAsk && !app.Settings.HasPassword)
            {
                if (!Ask.YesNo(this, L.T("Bu rejim üçün şifrə lazımdır, amma hələ təyin edilməyib.\nİndi təyin etmək istəyirsən?",
                                         "This mode needs a password, but none is set yet.\nSet one now?")))
                    return;
                ChangePw();
                if (!app.Settings.HasPassword) return;
            }
            var ib = inbox.Text.Trim();
            try
            {
                if (ib.Length > 0) ib = Path.GetFullPath(ib);
            }
            catch { }
            if (ib.Length > 0 && string.Equals(ib.TrimEnd('\\'), Settings.DefaultInbox.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) ib = "";
            // clipboard sharing stays on inside the app (no longer a setting)
            app.ApplySettings(name.Text.Trim(), mode, p, ib, tray.Checked, true, autostart.Checked);
            app.Settings.Set("fx_sounds", fxSounds.Checked);
            app.Settings.Set("fx_anim", fxAnim.Checked);
            app.Settings.Set("fx_volume", vol.Value);
            app.Settings.Set("auto_update", autoUpdate.Checked);
            bool wantAdmin = admin.Checked;
            Close();
            if (wantAdmin != adminWas) app.SetAdminMode(wantAdmin);
        }
    }


    // ---------------------------------------------------------------- Android phone (adb + scrcpy)
    sealed class PhoneDialog : DarkDialog
    {
        const string HelpAz =
            "1) Telefon və bu kompüter eyni Wi-Fi şəbəkəsində olsun.\n" +
            "2) Ayarlar → Telefon haqqında → \"Build number\"a 7 dəfə bas (Developer options açılır).\n" +
            "3) Developer options → Wireless debugging-i aç.\n" +
            "4) İlk dəfə: \"Pair device with pairing code\" bas, aşağıda IP, pair portu və 6 rəqəmli\n" +
            "    kodu yazıb \"Cütləşdir\" bas.\n" +
            "5) Qoşulma portu: Wireless debugging ekranında IP-nin yanında yazılan port.\n" +
            "IP olaraq Wireless debugging ekranında görünən ünvanı yaz.";
        const string HelpEn =
            "1) The phone and this computer must be on the same Wi-Fi network.\n" +
            "2) Settings → About phone → tap \"Build number\" 7 times (Developer options appear).\n" +
            "3) Developer options → turn on Wireless debugging.\n" +
            "4) First time: tap \"Pair device with pairing code\", enter the IP, pair port and 6-digit\n" +
            "    code below and press \"Pair\".\n" +
            "5) Connect port: the port shown next to the IP on the Wireless debugging screen.\n" +
            "For the IP enter the address shown on the Wireless debugging screen.";

        readonly MainForm app;
        readonly Device item;
        readonly TextBox name, ip, port, pairPort, code;
        readonly CheckBox audio;
        readonly Label status;

        public PhoneDialog(MainForm app, Device item = null) : base(L.T("Android telefon", "Android phone"))
        {
            this.app = app;
            this.item = item;
            TopMost = false;
            Body.Controls.Add(T.Label(L.T("📱  Android telefon", "📱  Android phone") +
                                      (item != null ? L.T(" — dəyiş", " — edit") : L.T(" əlavə et", " — add")), 13, true));
            var help = new Label
            {
                Text = L.T(HelpAz, HelpEn), AutoSize = true, BackColor = T.Card, ForeColor = T.Muted, Font = T.F(9),
                Padding = new Padding(T.D(12), T.D(10), T.D(12), T.D(10)), Margin = new Padding(0, T.D(10), 0, 0), UseMnemonic = false,
            };
            Body.Controls.Add(help);

            var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, BackColor = T.Panel, Margin = new Padding(0, T.D(12), 0, 0) };
            name = T.Entry(22);
            ip = T.Entry(22);
            port = T.Entry(8);
            AddRow(grid, L.T("Ad:", "Name:"), name);
            AddRow(grid, L.T("Telefonun IP-si:", "Phone IP:"), ip);
            AddRow(grid, L.T("Qoşulma portu:", "Connect port:"), port);
            Body.Controls.Add(grid);
            audio = T.Check(L.T("Telefonun səsi də gəlsin (daha çox internet)", "Also bring the phone's sound (uses more data)"), item?.Audio ?? false);
            Body.Controls.Add(audio);
            if (item != null)
            {
                name.Text = item.Name;
                ip.Text = item.Host;
                port.Text = item.Port.ToString();
            }

            var pair = T.Stack(T.Card, new Padding(T.D(10), T.D(8), T.D(10), T.D(8)));
            pair.Margin = new Padding(0, T.D(12), 0, 0);
            pair.Controls.Add(T.Label(L.T("Cütləşdirmə (yalnız ilk dəfə):", "Pairing (first time only):"), 9, true, null, T.Card));
            var prow = T.Row(T.Card);
            prow.Margin = new Padding(0, T.D(4), 0, 0);
            var l1 = T.Label(L.T("Pair portu:", "Pair port:"), 9, false, T.Muted, T.Card);
            l1.Margin = new Padding(0, T.D(4), T.D(4), 0);
            prow.Controls.Add(l1);
            pairPort = T.Entry(7);
            prow.Controls.Add(pairPort);
            var l2 = T.Label(L.T("Kod:", "Code:"), 9, false, T.Muted, T.Card);
            l2.Margin = new Padding(T.D(10), T.D(4), T.D(4), 0);
            prow.Controls.Add(l2);
            code = T.Entry(8);
            prow.Controls.Add(code);
            var pb = T.Button(L.T("Cütləşdir", "Pair"), DoPair, "dark", 9, true, 10, 3);
            pb.Margin = new Padding(T.D(10), 0, 0, 0);
            prow.Controls.Add(pb);
            pair.Controls.Add(prow);
            Body.Controls.Add(pair);

            status = T.Label("", 9, false, T.Muted);
            status.MaximumSize = new Size(T.D(520), 0);
            status.Margin = new Padding(0, T.D(8), 0, 0);
            Body.Controls.Add(status);
            var row = ButtonRow(T.Button(L.T("Yadda saxla", "Save"), Save), T.Button(L.T("Ləğv et", "Cancel"), Close, "dark"));
            Body.Controls.Add(row);
            StretchRow(row);
            Shown += (s, e) => name.Focus();
        }

        static void AddRow(TableLayoutPanel g, string label, Control c)
        {
            var l = T.Label(label, 9, false, T.Muted);
            l.Margin = new Padding(0, T.D(6), T.D(10), 0);
            c.Margin = new Padding(0, T.D(3), 0, T.D(3));
            g.Controls.Add(l);
            g.Controls.Add(c);
        }

        void SetStatus(string text, Color color)
        {
            if (IsDisposed) return;
            status.Text = text;
            status.ForeColor = color;
        }

        void DoPair()
        {
            var ipv = ip.Text.Trim();
            if (ipv.Length == 0)
            {
                SetStatus(L.T("Telefonun IP-sini yaz.", "Enter the phone's IP."), T.Accent);
                return;
            }
            if (!int.TryParse(pairPort.Text.Trim(), out int pp))
            {
                SetStatus(L.T("Pair portu rəqəm olmalıdır.", "The pair port must be a number."), T.Accent);
                return;
            }
            var c = code.Text.Trim();
            if (c.Length == 0)
            {
                SetStatus(L.T("6 rəqəmli kodu yaz.", "Enter the 6-digit code."), T.Accent);
                return;
            }
            SetStatus(L.T("Cütləşdirilir…", "Pairing…"), T.Text);
            app.PhonePair(ipv, pp, c, (ok, text) =>
                SetStatus(ok ? L.T("✔ Cütləşdirildi. İndi qoşulma portunu yazıb yadda saxla.", "✔ Paired. Now enter the connect port and save.")
                             : L.T("Alınmadı: ", "Failed: ") + text, ok ? T.Green : T.Accent));
        }

        void Save()
        {
            var ipv = ip.Text.Trim();
            if (ipv.Length == 0)
            {
                SetStatus(L.T("Telefonun IP-sini yaz.", "Enter the phone's IP."), T.Accent);
                return;
            }
            if (!int.TryParse(port.Text.Trim(), out int p) || p <= 0 || p >= 65536)
            {
                SetStatus(L.T("Qoşulma portu rəqəm olmalıdır.", "The connect port must be a number."), T.Accent);
                return;
            }
            var n = name.Text.Trim();
            if (n.Length == 0) n = L.T("Telefon", "Phone");
            if (item != null)
                app.Store.Update(item.Id, new System.Text.Json.Nodes.JsonObject { ["name"] = n, ["host"] = ipv, ["port"] = p, ["audio"] = audio.Checked });
            else
                app.Store.Add("phone", ipv, p, n, new System.Text.Json.Nodes.JsonObject { ["audio"] = audio.Checked });
            app.RefreshCards();
            Close();
        }
    }

    /// <summary>"Set up the phone automatically (USB)" — gives the SamirBeam phone app all its permissions over adb.</summary>
    sealed class AdbDialog : DarkDialog
    {
        readonly TextBox box;
        readonly FlatButton start;
        bool running;

        public AdbDialog() : base(L.T("Telefonu avtomatik qur (USB)", "Set up the phone automatically (USB)"))
        {
            TopMost = false;
            var l = T.Label(L.T("Telefonu kabel ilə qoş. Telefonda bir dəfə “USB sazlama” açıq olmalıdır.\n" +
                                "SamirBeam lazım olan bütün icazələri özü verəcək — Əlçatanlıq da daxil.",
                                "Connect the phone with a cable. “USB debugging” must be on once on the phone.\n" +
                                "SamirBeam will give itself every permission it needs — Accessibility included."));
            l.Margin = new Padding(0, 0, 0, T.D(10));
            Body.Controls.Add(l);
            box = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = T.Card, ForeColor = T.Text,
                BorderStyle = BorderStyle.None, Font = T.F(10), Width = T.D(560), Height = T.D(300),
            };
            Body.Controls.Add(box);
            start = T.Button(L.T("Başla", "Start"), Start);
            var row = ButtonRow(start, T.Button(L.T("Bağla", "Close"), Close, "dark"));
            Body.Controls.Add(row);
            StretchRow(row);
        }

        void LogLine(string text)
        {
            try
            {
                if (IsDisposed) return;
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed) return;
                    box.AppendText(text + Environment.NewLine);
                }));
            }
            catch { }
        }

        void Start()
        {
            if (running) return;
            running = true;
            start.On = false;
            AdbSetup.Flow(LogLine, (ok, msg) =>
            {
                LogLine("");
                LogLine((ok ? "✓ " : "✕ ") + msg);
                if (ok) LogLine(L.T("Telefonda SamirBeam-ı aç — sihirbaz yaşıl olmalıdır.", "Open SamirBeam on the phone — the wizard should be green."));
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        running = false;
                        if (!start.IsDisposed) start.On = true;
                    }));
                }
                catch { }
            });
        }
    }
}
