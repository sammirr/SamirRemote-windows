// Small windows: theme, "Allow / Deny" request, password, and the app icon.
using System.Drawing.Drawing2D;
using System.Media;

namespace SamirBeam
{
    static class Theme
    {
        public static readonly Color Bg = Color.FromArgb(10, 15, 28);
        public static readonly Color Panel = Color.FromArgb(18, 26, 43);
        public static readonly Color Line = Color.FromArgb(36, 48, 72);
        public static readonly Color Text = Color.FromArgb(234, 240, 255);
        public static readonly Color Muted = Color.FromArgb(140, 152, 180);
        public static readonly Color Green = Color.FromArgb(46, 230, 166);
        public static readonly Color Blue = Color.FromArgb(91, 140, 255);
        public static readonly Color Alert = Color.FromArgb(255, 159, 67);
        public static readonly Color Red = Color.FromArgb(255, 92, 92);

        public static Font F(float size, bool bold = false) => new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular);

        public static Label Lbl(string text, float size = 9.5f, bool bold = false, Color? color = null)
        {
            return new Label
            {
                Text = text, AutoSize = true, Font = F(size, bold), ForeColor = color ?? Text, BackColor = Color.Transparent,
                Margin = new Padding(0, 4, 0, 2),
            };
        }

        public static Button Btn(string text, bool primary = false)
        {
            var b = new Button
            {
                Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, Font = F(9.5f, primary),
                BackColor = primary ? Green : Panel, ForeColor = primary ? Bg : Text,
                Padding = new Padding(10, 3, 10, 3), Margin = new Padding(0, 4, 8, 4), Cursor = Cursors.Hand,
                UseVisualStyleBackColor = false,
            };
            b.FlatAppearance.BorderColor = primary ? Green : Line;
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        public static CheckBox Check(string text)
        {
            return new CheckBox
            {
                Text = text, AutoSize = true, Font = F(9.5f), ForeColor = Text, BackColor = Color.Transparent,
                Margin = new Padding(0, 4, 0, 2), FlatStyle = FlatStyle.Standard,
            };
        }

        public static TextBox Box(int width, bool password = false)
        {
            return new TextBox
            {
                Width = width, Font = F(10f), BackColor = Panel, ForeColor = Text, BorderStyle = BorderStyle.FixedSingle,
                UseSystemPasswordChar = password, Margin = new Padding(0, 2, 8, 4),
            };
        }

        /// <summary>The app icon: a green "beam" on a dark round tile (drawn, no image file needed).</summary>
        public static Icon MakeIcon(int size = 64)
        {
            using var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                float r = size * 0.22f;
                using (var path = new GraphicsPath())
                {
                    path.AddArc(0, 0, r * 2, r * 2, 180, 90);
                    path.AddArc(size - r * 2 - 1, 0, r * 2, r * 2, 270, 90);
                    path.AddArc(size - r * 2 - 1, size - r * 2 - 1, r * 2, r * 2, 0, 90);
                    path.AddArc(0, size - r * 2 - 1, r * 2, r * 2, 90, 90);
                    path.CloseFigure();
                    using var bg = new SolidBrush(Bg);
                    g.FillPath(bg, path);
                }
                using var pen = new Pen(Green, size * 0.11f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(pen, size * 0.24f, size * 0.70f, size * 0.70f, size * 0.30f);
                using var dot = new SolidBrush(Green);
                float d = size * 0.20f;
                g.FillEllipse(dot, size * 0.64f, size * 0.18f, d, d);
                using var dot2 = new SolidBrush(Blue);
                g.FillEllipse(dot2, size * 0.14f, size * 0.62f, d * 0.8f, d * 0.8f);
            }
            IntPtr h = bmp.GetHicon();
            var icon = (Icon)Icon.FromHandle(h).Clone();
            DestroyIcon(h);
            return icon;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr h);
    }

    /// <summary>"Allow / Deny" for an incoming connection. Denied automatically after 30 s.</summary>
    sealed class ApproveForm : Form
    {
        const int TimeoutSec = 30;
        int left = TimeoutSec;
        readonly Label timerLabel;
        readonly System.Windows.Forms.Timer timer;
        readonly Action<bool> onResult;
        bool done;

        public ApproveForm(string name, string ip, Action<bool> onResult)
        {
            this.onResult = onResult;
            Text = AppInfo.Name + " — " + L.T("qoşulma istəyi", "connection request");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            ShowInTaskbar = true;
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(20);
            Icon = Theme.MakeIcon(32);

            var col = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, BackColor = Theme.Panel };
            col.Controls.Add(Theme.Lbl("🔔  " + L.T("Qoşulma istəyi", "Connection request"), 13, true));
            col.Controls.Add(Theme.Lbl($"{name}  ({ip})", 11));
            col.Controls.Add(Theme.Lbl(L.T("bu kompüteri uzaqdan idarə etmək istəyir.", "wants to control this computer remotely."), 10, false, Theme.Muted));
            timerLabel = Theme.Lbl("", 9, false, Theme.Muted);
            col.Controls.Add(timerLabel);
            var row = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Margin = new Padding(0, 14, 0, 0), BackColor = Theme.Panel };
            var allow = Theme.Btn(L.T("İcazə ver", "Allow"), true);
            var deny = Theme.Btn(L.T("Rədd et", "Deny"));
            allow.Click += (s, e) => Finish(true);
            deny.Click += (s, e) => Finish(false);
            row.Controls.Add(allow);
            row.Controls.Add(deny);
            col.Controls.Add(row);
            Controls.Add(col);

            timer = new System.Windows.Forms.Timer { Interval = 1000 };
            timer.Tick += (s, e) => Tick();
            Tick();
            timer.Start();
            Shown += (s, e) =>
            {
                Activate();
                try { SystemSounds.Asterisk.Play(); } catch { }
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
            timerLabel.Text = L.T($"{left} saniyə ərzində cavab verilməsə, rədd ediləcək.",
                                  $"Will be denied if not answered within {left} seconds.");
            left--;
        }

        void Finish(bool ok)
        {
            if (done) return;
            done = true;
            timer.Stop();
            Close();
            onResult(ok);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (!done)
            {
                done = true;
                timer.Stop();
                onResult(false);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Set the password for connecting to this computer (at least 8 characters).</summary>
    sealed class PasswordForm : Form
    {
        public string Password { get; private set; }

        public PasswordForm()
        {
            Text = L.T("Şifrə təyin et", "Set password");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Panel;
            ForeColor = Theme.Text;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(20);
            ShowInTaskbar = false;

            var col = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, BackColor = Theme.Panel };
            col.Controls.Add(Theme.Lbl(L.T("Bu kompüterə qoşulmaq üçün şifrə", "Password for connecting to this computer"), 12, true));
            col.Controls.Add(Theme.Lbl(L.T("Ən az 8 simvol. Bu şifrəni yalnız özün bil.", "At least 8 characters. Keep this password to yourself."), 9, false, Theme.Muted));
            col.Controls.Add(Theme.Lbl(L.T("Yeni şifrə:", "New password:"), 9, false, Theme.Muted));
            var e1 = Theme.Box(280, true);
            col.Controls.Add(e1);
            col.Controls.Add(Theme.Lbl(L.T("Təkrar:", "Repeat:"), 9, false, Theme.Muted));
            var e2 = Theme.Box(280, true);
            col.Controls.Add(e2);
            var err = Theme.Lbl("", 9, false, Theme.Alert);
            col.Controls.Add(err);
            var row = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Margin = new Padding(0, 10, 0, 0), BackColor = Theme.Panel };
            var save = Theme.Btn(L.T("Yadda saxla", "Save"), true);
            var cancel = Theme.Btn(L.T("Ləğv et", "Cancel"));
            row.Controls.Add(save);
            row.Controls.Add(cancel);
            col.Controls.Add(row);
            Controls.Add(col);

            save.Click += (s, e) =>
            {
                if (e1.Text.Length < 8) err.Text = L.T("Şifrə ən az 8 simvol olmalıdır.", "The password must be at least 8 characters.");
                else if (e1.Text != e2.Text) err.Text = L.T("Şifrələr eyni deyil.", "The passwords don't match.");
                else
                {
                    Password = e1.Text;
                    DialogResult = DialogResult.OK;
                    Close();
                }
            };
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            AcceptButton = save;
            CancelButton = cancel;
        }
    }
}
