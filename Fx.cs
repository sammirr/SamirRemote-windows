// Connection sounds ("Cosmic gate"), the beam animation and the opening animation —
// a port of fx.py (same math and timings as the Python version and the APK).
using System.Drawing.Drawing2D;
using System.Media;
using System.Text;

namespace SamirBeam
{
    static class Fx
    {
        public const string OPEN = "open", TICK = "tick", CONNECTED = "connected", LOST = "lost", INCOMING = "incoming", BYE = "bye";

        static Settings settings;
        static readonly object Lk = new object();
        static SoundPlayer player;                 // kept alive while it plays

        public static void Init(Settings s) => settings = s;

        public static bool SoundsOn => settings == null || settings.Bool("fx_sounds", true);
        public static bool AnimOn => settings == null || settings.Bool("fx_anim", true);

        public static int Volume
        {
            get
            {
                int v = settings == null ? 70 : settings.Int("fx_volume", 70);
                return Math.Max(0, Math.Min(100, v));
            }
        }

        // ---------------------------------------------------------------- synthesis
        const int RATE = 44100;
        const double TAIL = 1.3;

        sealed class Ev
        {
            public string Kind, Typ, Filt;
            public double T0, F1, F2, A, D, V, Dur, F, Ratio, Idx;
        }

        static Ev Osc(string typ, double t0, double f1, double f2, double a, double d, double v) =>
            new Ev { Kind = "osc", Typ = typ, T0 = t0, F1 = f1, F2 = f2, A = a, D = d, V = v };

        static Ev Noise(double t0, double dur, double v, string filt, double f1, double f2) =>
            new Ev { Kind = "noise", T0 = t0, Dur = dur, V = v, Filt = filt, F1 = f1, F2 = f2 };

        static Ev Fm(double t0, double f, double d, double v, double ratio, double idx) =>
            new Ev { Kind = "fm", T0 = t0, F = f, D = d, V = v, Ratio = ratio, Idx = idx };

        static readonly (double Send, Ev[] Events) DOOR_OPEN = (0.45, new[]
        {
            Osc("sq", 0.00, 1200, 0, 0.001, 0.03, 0.15),
            Noise(0.03, 0.55, 0.30, "hp", 6000, 1500),
            Osc("sin", 0.03, 180, 320, 0.03, 0.50, 0.15),
            Osc("sq", 0.60, 900, 0, 0.001, 0.04, 0.12),
            Fm(0.62, 1318.5, 0.60, 0.06, 3.0, 1.0),
        });

        static readonly (double Send, Ev[] Events) DOOR_CLOSE = (0.50, new[]
        {
            Noise(0.00, 0.35, 0.25, "hp", 1500, 5000),
            Osc("sin", 0.00, 260, 140, 0.03, 0.32, 0.15),
            Osc("sin", 0.36, 90, 35, 0.003, 0.60, 0.60),
            Noise(0.36, 0.20, 0.35, "lp", 400, 100),
            Osc("sq", 0.37, 500, 0, 0.001, 0.04, 0.10),
        });

        static readonly (double Send, Ev[] Events) INTRO = (0.50, new[]
        {
            Noise(0.00, 0.90, 0.16, "hp", 800, 4500),
            Osc("sq", 0.85, 1100, 0, 0.001, 0.03, 0.08),
            Fm(0.90, 1318.5, 0.90, 0.05, 3.0, 1.0),
            Fm(1.55, 1568.0, 0.35, 0.035, 3.0, 1.0),
            Fm(2.45, 1175.0, 0.35, 0.035, 3.0, 1.0),
            Osc("sq", 3.15, 900, 0, 0.001, 0.03, 0.06),
        });

        static double Env(int i, double a, double d, double v)
        {
            double t = (double)i / RATE;
            if (t < a) return 0.0001 * Math.Pow(v / 0.0001, t / a);
            t -= a;
            if (t < d) return v * Math.Pow(0.0001 / v, t / d);
            return 0.0;
        }

        static double Ramp(double f1, double f2, double t, double dur) =>
            f2 != 0 ? f1 * Math.Pow(f2 / f1, Math.Min(1.0, t / dur)) : f1;

        sealed class Rng
        {
            uint x = 2463534242;

            public double Next()
            {
                uint v = x;
                v ^= v << 13;
                v ^= v >> 17;
                v ^= v << 5;
                x = v;
                return v / 2147483648.0 - 1.0;
            }
        }

        static (double b0, double b1, double b2, double a1, double a2) Biquad(string kind, double fc, double q = 0.7071)
        {
            double w = 2 * Math.PI * Math.Min(fc, RATE * 0.45) / RATE;
            double cs = Math.Cos(w), al = Math.Sin(w) / (2 * q);
            double b0, b1, b2;
            if (kind == "lp")
            {
                b0 = b2 = (1 - cs) / 2;
                b1 = 1 - cs;
            }
            else
            {
                b0 = b2 = (1 + cs) / 2;
                b1 = -(1 + cs);
            }
            double a0 = 1 + al;
            return (b0 / a0, b1 / a0, b2 / a0, (-2 * cs) / a0, (1 - al) / a0);
        }

        static double[] Render((double Send, Ev[] Events) spec)
        {
            double maxT0 = spec.Events.Max(e => e.T0);
            int n = (int)(RATE * (maxT0 + 1.0 + TAIL));
            var dry = new double[n];
            var rng = new Rng();
            foreach (var e in spec.Events)
            {
                if (e.Kind == "osc")
                {
                    int s0 = (int)(e.T0 * RATE), m = (int)((e.A + e.D) * RATE);
                    double ph = 0;
                    for (int i = 0; i < m; i++)
                    {
                        if (s0 + i >= n) break;
                        ph += 2 * Math.PI * Ramp(e.F1, e.F2, (double)i / RATE, e.A + e.D) / RATE;
                        double w = Math.Sin(ph);
                        if (e.Typ == "sq") w = w >= 0 ? 1.0 : -1.0;
                        dry[s0 + i] += w * Env(i, e.A, e.D, e.V);
                    }
                }
                else if (e.Kind == "noise")
                {
                    int s0 = (int)(e.T0 * RATE), m = (int)(e.Dur * RATE);
                    double x1 = 0, x2 = 0, y1 = 0, y2 = 0;
                    var co = Biquad(e.Filt, e.F1);
                    for (int i = 0; i < m; i++)
                    {
                        if (s0 + i >= n) break;
                        if (i % 32 == 0) co = Biquad(e.Filt, Ramp(e.F1, e.F2, (double)i / RATE, e.Dur));
                        double x = rng.Next();
                        double y = co.b0 * x + co.b1 * x1 + co.b2 * x2 - co.a1 * y1 - co.a2 * y2;
                        x2 = x1; x1 = x; y2 = y1; y1 = y;
                        dry[s0 + i] += y * Env(i, e.Dur * 0.4, e.Dur * 0.6, e.V);
                    }
                }
                else
                {
                    int s0 = (int)(e.T0 * RATE), m = (int)((0.004 + e.D) * RATE);
                    double pc = 0, pm = 0;
                    for (int i = 0; i < m; i++)
                    {
                        if (s0 + i >= n) break;
                        double t = (double)i / RATE;
                        double depth = e.F * e.Idx * Math.Pow(1.0 / (e.F * e.Idx), Math.Min(1.0, t / e.D));
                        pm += 2 * Math.PI * e.F * e.Ratio / RATE;
                        pc += 2 * Math.PI * (e.F + depth * Math.Sin(pm)) / RATE;
                        dry[s0 + i] += Math.Sin(pc) * Env(i, 0.004, e.D, e.V);
                    }
                }
            }
            // Schroeder reverb: 4 combs + 2 allpasses
            var wet = new double[n];
            foreach (var (dl, fb) in new[] { (1557, 0.80), (1617, 0.79), (1491, 0.78), (1422, 0.77) })
            {
                var buf = new double[dl];
                int k = 0;
                double lp = 0;
                for (int i = 0; i < n; i++)
                {
                    double o = buf[k];
                    lp = o * 0.75 + lp * 0.25;
                    buf[k] = dry[i] + lp * fb;
                    k = k + 1 < dl ? k + 1 : 0;
                    wet[i] += o * 0.25;
                }
            }
            foreach (int dl in new[] { 225, 556 })
            {
                var buf = new double[dl];
                int k = 0;
                for (int i = 0; i < n; i++)
                {
                    double bo = buf[k], x = wet[i];
                    double y = -0.5 * x + bo;
                    buf[k] = x + 0.5 * y;
                    k = k + 1 < dl ? k + 1 : 0;
                    wet[i] = y;
                }
            }
            int len = n;
            var mix = new double[n];
            for (int i = 0; i < n; i++) mix[i] = dry[i] + wet[i] * spec.Send * 0.9;
            while (len > 1 && Math.Abs(mix[len - 1]) < 1e-4) len--;           // trim trailing silence
            if (len < n) Array.Resize(ref mix, len);
            return mix;
        }

        static double[] Samples(string kind)
        {
            double[] mix;
            double target;
            if (kind == OPEN)
            {
                mix = Render(INTRO);
                target = 0.6;
            }
            else
            {
                mix = Render(kind == LOST || kind == BYE ? DOOR_CLOSE : DOOR_OPEN);
                target = 0.85;
            }
            double peak = 0;
            foreach (var v in mix) peak = Math.Max(peak, Math.Abs(v));
            if (peak <= 0) peak = 1;
            for (int i = 0; i < mix.Length; i++) mix[i] = mix[i] * target / peak;
            return mix;
        }

        static byte[] WavBytes(string kind, int vol)
        {
            var s = Samples(kind);
            double k = vol / 100.0;
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            int dataLen = s.Length * 2;
            w.Write(Encoding.ASCII.GetBytes("RIFF"));
            w.Write(36 + dataLen);
            w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16);
            w.Write((short)1);
            w.Write((short)1);
            w.Write(RATE);
            w.Write(RATE * 2);
            w.Write((short)2);
            w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data"));
            w.Write(dataLen);
            foreach (var v in s)
                w.Write((short)(Math.Max(-1.0, Math.Min(1.0, v * k)) * 32767));
            w.Flush();
            return ms.ToArray();
        }

        static string WavPath(string kind, int vol)
        {
            var d = Path.Combine(AppInfo.AppDir, "fx");
            string name = kind == OPEN ? "intro" : (kind == LOST || kind == BYE ? "door_close" : "door_open");
            var p = Path.Combine(d, $"{name}_{vol}.wav");
            if (!File.Exists(p))
            {
                Directory.CreateDirectory(d);
                var tmp = p + ".tmp";
                File.WriteAllBytes(tmp, WavBytes(kind, vol));
                File.Move(tmp, p, true);
            }
            return p;
        }

        /// <summary>Plays the sound in the background; never throws. force — regardless of the setting (for testing).</summary>
        public static void Play(string kind, bool force = false)
        {
            if (!force && !SoundsOn) return;
            int vol = Volume;
            if (vol <= 0 || kind == TICK) return;
            vol = (int)(Math.Round(vol / 10.0) * 10);
            if (vol == 0) vol = 10;
            int v = vol;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    string path;
                    lock (Lk) path = WavPath(kind, v);
                    var p = new SoundPlayer(path);
                    p.Load();
                    lock (Lk)
                    {
                        player?.Stop();
                        player = p;
                    }
                    p.Play();
                }
                catch (Exception ex)
                {
                    Log.Error("fx sound: " + ex.Message);
                }
            });
        }

        /// <summary>Renders the sound files once in the background (the first sound then plays without delay).</summary>
        public static void Warm()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    int vol = (int)(Math.Round(Volume / 10.0) * 10);
                    if (vol <= 0) return;
                    lock (Lk)
                    {
                        WavPath(OPEN, vol);
                        WavPath(CONNECTED, vol);
                        WavPath(LOST, vol);
                    }
                }
                catch { }
            });
        }

        // ---------------------------------------------------------------- easing
        public static double Ease(double x)
        {
            x = Math.Max(0, Math.Min(1, x));
            return 1 - Math.Pow(1 - x, 3);
        }

        public static double Overshoot(double x)
        {
            double c1 = 1.4;
            return 1 + (c1 + 1) * Math.Pow(x - 1, 3) + c1 * Math.Pow(x - 1, 2);
        }

        public static double Back(double x)
        {
            x = Math.Max(0, Math.Min(1, x));
            double c1 = 1.70158, c3 = c1 + 1;
            return 1 + c3 * Math.Pow(x - 1, 3) + c1 * Math.Pow(x - 1, 2);
        }
    }

    enum BeamMode { Idle, Open, Connecting, Connected, Lost, Retry, Link }

    /// <summary>Beam between two devices, drawn on top of a control (fx.Beam).
    /// Coordinates are logical (96 dpi) — the caller scales the Graphics.</summary>
    sealed class Beam
    {
        public static readonly Color GREEN = T.C("#2BD67A"), GREEN_DIM = T.C("#1f6b45"), GREEN_BG = T.C("#06281a"),
            ORANGE = T.C("#fb8c00"), RED = T.C("#ff4d4d"), RED_BG = T.C("#1c0606"), RED_GLOW = T.C("#4a1010"),
            WHITE = Color.White, GRAY = T.C("#8a8a8a");
        public const double LINK_SECS = 1.5;

        static double? Dur(BeamMode m) => m switch
        {
            BeamMode.Open => 1.5,
            BeamMode.Connected => 0.9,
            BeamMode.Lost => 0.8,
            BeamMode.Link => LINK_SECS,
            _ => null,
        };

        readonly Control host;
        readonly System.Windows.Forms.Timer timer;
        public RectangleF Box;
        public RectangleF? Backdrop;
        public Color Bg = Color.Black;
        public string Left = "pc", Right = "pc";
        public string Fault;                       // "left" / "right" / null
        public BeamMode Mode { get; private set; } = BeamMode.Idle;
        double t0;
        Action done;
        bool frozen;                               // anim off: drawn once at the final time

        public Beam(Control host)
        {
            this.host = host;
            timer = new System.Windows.Forms.Timer { Interval = 16 };
            timer.Tick += (s, e) => Tick();
        }

        public bool Running => timer.Enabled;

        public void Play(BeamMode mode, Action onDone = null)
        {
            Mode = mode;
            done = onDone;
            t0 = Clock.Now();
            frozen = false;
            var dur = Dur(mode);
            if (!Fx.AnimOn)
            {
                frozen = true;
                timer.Stop();
                host.Invalidate();
                if (dur != null) Finish();
                return;
            }
            timer.Start();
            host.Invalidate();
        }

        public void Stop()
        {
            Mode = BeamMode.Idle;
            done = null;
            timer.Stop();
            host.Invalidate();
        }

        public void SetFault(string f)
        {
            Fault = f;
            host.Invalidate();
        }

        void Finish()
        {
            var d = done;
            done = null;
            try { d?.Invoke(); }
            catch (Exception ex) { Log.Error("fx done: " + ex.Message); }
        }

        void Tick()
        {
            if (host.IsDisposed)
            {
                timer.Stop();
                return;
            }
            host.Invalidate();
            var dur = Dur(Mode);
            if (dur != null && Clock.Now() - t0 >= dur.Value)
            {
                timer.Stop();
                host.Invalidate();
                Finish();
            }
        }

        double TimeNow()
        {
            var dur = Dur(Mode);
            if (frozen) return dur != null ? dur.Value + 0.01 : 0.0;
            double t = Clock.Now() - t0;
            if (dur != null && t > dur.Value) t = dur.Value + 0.0001;       // stays on the last frame
            return t;
        }

        // ---------------------------------------------------------------- drawing
        static Pen P(Color c, float w, bool round = true)
        {
            var p = new Pen(c, w);
            if (round)
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
            }
            return p;
        }

        static void Line(Graphics g, Color c, float w, double x1, double y1, double x2, double y2)
        {
            using var p = P(c, w);
            g.DrawLine(p, (float)x1, (float)y1, (float)x2, (float)y2);
        }

        static void Oval(Graphics g, Color? fill, Color? outline, float w, double x0, double y0, double x1, double y1)
        {
            var r = new RectangleF((float)x0, (float)y0, (float)(x1 - x0), (float)(y1 - y0));
            if (fill != null)
            {
                using var b = new SolidBrush(fill.Value);
                g.FillEllipse(b, r);
            }
            if (outline != null)
            {
                using var p = new Pen(outline.Value, w);
                g.DrawEllipse(p, r);
            }
        }

        void Ring(Graphics g, double cx, double cy, double q, double rmax, Color col, float w, Color? bg = null, double rmin = 5)
        {
            if (q < 0 || q > 1) return;
            double r = rmin + (rmax - rmin) * Fx.Ease(q);
            Oval(g, null, T.Mix(col, bg ?? Bg, q), w, cx - r, cy - r, cx + r, cy + r);
        }

        void Device(Graphics g, string kind, double x, double y, double s, Color col, double k = 1.0)
        {
            using var p = new Pen(col, 2);
            if (kind == "phone")
            {
                double bw = s * 0.5 * k, bh = s * 0.86 * k;
                g.DrawRectangle(p, (float)(x - bw / 2), (float)(y - bh / 2), (float)bw, (float)bh);
                g.DrawLine(p, (float)(x - bw * 0.18), (float)(y + bh * 0.36), (float)(x + bw * 0.18), (float)(y + bh * 0.36));
            }
            else
            {
                double bw = s * 0.92 * k, bh = s * 0.62 * k;
                double top = y - bh / 2 - s * 0.08, bot = y + bh / 2 - s * 0.08;
                g.DrawRectangle(p, (float)(x - bw / 2), (float)top, (float)bw, (float)(bot - top));
                g.DrawLine(p, (float)x, (float)bot, (float)x, (float)(bot + s * 0.14 * k));
                g.DrawLine(p, (float)(x - bw * 0.22), (float)(bot + s * 0.16 * k), (float)(x + bw * 0.22), (float)(bot + s * 0.16 * k));
            }
        }

        (Color, Color) FaultColors()
        {
            if (Fault == "left") return (RED, GRAY);
            if (Fault == "right") return (GREEN, RED);
            return (T.Mix(RED, WHITE, 0.35), RED);
        }

        void Cross(Graphics g, double x, double y, double r, Color col)
        {
            if (r <= 0.5) return;
            Oval(g, Backdrop == null ? Bg : RED_BG, col, 2, x - r * 1.9, y - r * 1.9, x + r * 1.9, y + r * 1.9);
            Line(g, col, 3, x - r, y - r, x + r, y + r);
            Line(g, col, 3, x - r, y + r, x + r, y - r);
        }

        void GlowLine(Graphics g, double x1, double y, double x2, Color col, Color bg)
        {
            foreach (var (w, k) in new[] { (11f, 0.82), (7f, 0.62), (4f, 0.3) })
                Line(g, T.Mix(col, bg, k), w, x1, y, x2, y);
            Line(g, T.Mix(col, WHITE, 0.25), 2, x1, y, x2, y);
        }

        public void Draw(Graphics g)
        {
            if (Mode == BeamMode.Idle) return;
            double t = TimeNow();
            var box = Box;
            if (box.Width <= 0 || box.Height <= 0) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Color bg = Bg;
            if (Backdrop != null && (Mode == BeamMode.Link || Mode == BeamMode.Lost || Mode == BeamMode.Retry))
            {
                bool link = Mode == BeamMode.Link;
                Color baseC = link ? GREEN_BG : RED_BG;
                Color glowC = link ? T.Mix(GREEN_BG, GREEN, 0.22) : RED_GLOW;
                double fadeIn = Mode != BeamMode.Retry ? Math.Min(1.0, t / (link ? 0.25 : 0.3)) : 1.0;
                double fadeOut = 0;
                if (link && t >= LINK_SECS - 0.3) fadeOut = Math.Min(1.0, (t - (LINK_SECS - 0.3)) / 0.3);
                var col = T.Mix(Bg, baseC, fadeIn * (1 - fadeOut));
                var bd = Backdrop.Value;
                using (var b = new SolidBrush(col)) g.FillRectangle(b, bd);
                double cx_ = bd.X + bd.Width / 2, cy_ = bd.Y + bd.Height / 2;
                for (int j = 0; j < 22; j++)
                {
                    double r = 0.55 - j * 0.021;
                    double rr = Math.Min(bd.Width, bd.Height) * r;
                    double k = (j + 1) / 22.0 * fadeIn * (1 - fadeOut);
                    Oval(g, T.Mix(col, glowC, k), null, 0, cx_ - rr * 1.7, cy_ - rr, cx_ + rr * 1.7, cy_ + rr);
                }
                bg = (fadeOut > 0 || fadeIn < 1) ? col : baseC;
            }
            double x0 = box.X, y0 = box.Y, w = box.Width, h = box.Height;
            double cy = y0 + h / 2, cx = x0 + w / 2;
            double s = Math.Min(46, h * 0.45);
            double pad = 18;
            double lx = x0 + pad + s, rx = x0 + w - pad - s;
            double shake = 0;
            if (Mode == BeamMode.Lost && t < 0.38) shake = Math.Sin(t * 1000 / 22) * 6 * (1 - t / 0.38);
            lx += shake;
            rx += shake;
            Color left = GREEN, right = GREEN;
            double rk = 1.0;
            switch (Mode)
            {
                case BeamMode.Open:
                {
                    double p = Fx.Ease(Math.Min(1.0, t / 0.9));
                    double fade = t < 1.1 ? 0.0 : Math.Min(1.0, (t - 1.1) / 0.4);
                    Line(g, T.Mix(GREEN, bg, fade), 3, lx, cy, lx + (rx - lx) * p, cy);
                    if (t > 0.45) Ring(g, cx + shake, cy, (t - 0.45) / 0.9, 95, GREEN, 2);
                    break;
                }
                case BeamMode.Link:
                {
                    double fo = t < LINK_SECS - 0.3 ? 0.0 : Math.Min(1.0, (t - (LINK_SECS - 0.3)) / 0.3);
                    double p = Fx.Ease(Math.Min(1.0, t / 0.75));
                    double head = lx + (rx - lx) * p;
                    var gcol = T.Mix(GREEN, bg, fo);
                    GlowLine(g, lx, cy, head, gcol, bg);
                    if (p < 1.0)
                    {
                        foreach (var (r, k) in new[] { (9.0, 0.7), (6.0, 0.35), (3.0, 0.0) })
                            Oval(g, T.Mix(T.Mix(GREEN, WHITE, 0.5), bg, k), null, 0, head - r, cy - r, head + r, cy + r);
                    }
                    if (t > 0.75)
                    {
                        double q = (t - 0.75) / 0.35;
                        rk = q < 1 ? 1 + 0.22 * Math.Sin(Math.PI * q) : 1.0;
                        Ring(g, rx + s / 2, cy, (t - 0.75) / 0.6, 120, GREEN, 2, bg, s * 0.6);
                        Ring(g, rx + s / 2, cy, (t - 0.92) / 0.55, 90, GREEN, 2, bg, s * 0.6);
                    }
                    else
                        right = GREEN_DIM;
                    left = T.Mix(GREEN, bg, fo);
                    right = T.Mix(right, bg, fo);
                    break;
                }
                case BeamMode.Connecting:
                {
                    right = ORANGE;
                    double ph = (t % 1.4) / 1.4;
                    double p = Math.Sin(Math.PI * ph) * 0.5;
                    Line(g, GREEN, 3, lx, cy, lx + (rx - lx) * p, cy);
                    for (int i = 0; i < 2; i++)
                    {
                        double q = ((t + i * 0.7) % 1.4) / 1.1;
                        Ring(g, cx, cy, q, 100, GREEN, 2);
                    }
                    break;
                }
                case BeamMode.Connected:
                {
                    double p = Math.Min(1.0, Fx.Overshoot(Math.Min(1.0, t / 0.45)));
                    Line(g, GREEN, 3, lx, cy, lx + (rx - lx) * p, cy);
                    if (t > 0.43)
                    {
                        double q = (t - 0.43) / 0.35;
                        rk = q < 1 ? 1 + 0.18 * Math.Sin(Math.PI * q) : 1.0;
                        Ring(g, cx, cy, (t - 0.43) / 0.45, 130, GREEN, 2);
                    }
                    else
                        right = GREEN_DIM;
                    break;
                }
                case BeamMode.Lost:
                {
                    (left, right) = FaultColors();
                    double p = Math.Min(1.0, Math.Max(0.0, (t - 0.15) / 0.6));
                    var col = T.Mix(RED, bg, p);
                    double half = (rx - lx) / 2 * (1 - p);
                    if (half > 0.5)
                    {
                        Line(g, col, 3, lx, cy, lx + half, cy);
                        Line(g, col, 3, rx - half, cy, rx, cy);
                    }
                    if (t > 0.15 && t < 0.6 && Backdrop == null) Ring(g, cx + shake, cy, (t - 0.15) / 0.45, 80, RED, 2);
                    if (t > 0.45)
                    {
                        double k = Fx.Ease((t - 0.45) / 0.3);
                        Cross(g, cx + shake, cy, 9 * k, T.Mix(bg, RED, k));
                    }
                    break;
                }
                case BeamMode.Retry:
                {
                    (left, right) = FaultColors();
                    double blink = 0.35 + 0.65 * Math.Abs(Math.Sin(t / 0.42));
                    using (var p = new Pen(T.Mix(bg, RED, blink), 3) { DashPattern = new[] { 8f / 3f, 7f / 3f } })
                        g.DrawLine(p, (float)lx, (float)cy, (float)rx, (float)cy);
                    Cross(g, cx, cy, 9, T.Mix(bg, RED, 1.0 - 0.5 * blink));
                    break;
                }
            }
            Device(g, Left, x0 + pad + s / 2 + shake, cy, s, left);
            Device(g, Right, x0 + w - pad - s / 2 + shake, cy, s, right, rk);
        }
    }

    /// <summary>Opening animation (fx.Splash): letters drop in, a light band sweeps, a glowing beam opens,
    /// then a short phone ⇄ computer control scene. Logical coordinates (the caller scales the Graphics).</summary>
    sealed class SplashAnim
    {
        public const double SECS = 3.3;
        const string WORD = "SamirBeam";
        readonly float w, h;
        readonly Color bg, textCol, accent, muted;
        readonly string subtitle;
        readonly string[] captions;
        readonly float size = 30;
        readonly float[] widths;
        readonly float total, cx, cy, sy;
        readonly double t0 = Clock.Now();
        readonly bool anim = Fx.AnimOn;
        readonly Dictionary<(int, bool), Font> fonts = new Dictionary<(int, bool), Font>();

        public SplashAnim(float w, float h, Color bg, Color textCol, Color accent, Color muted, string subtitle, float cyPos)
        {
            this.w = w; this.h = h; this.bg = bg; this.textCol = textCol; this.accent = accent; this.muted = muted;
            this.subtitle = subtitle;
            captions = new[]
            {
                L.T("Telefondan kompüteri idarə et", "Control a PC from your phone"),
                L.T("Kompüterdən telefonu idarə et", "Control your phone from a PC"),
            };
            widths = new float[WORD.Length];
            using (var bmp = new Bitmap(4, 4))
            using (var g = Graphics.FromImage(bmp))
            {
                var f = FontFor((int)size);
                for (int i = 0; i < WORD.Length; i++)
                    widths[i] = g.MeasureString(WORD[i].ToString(), f, PointF.Empty, StringFormat.GenericTypographic).Width + 1.5f;
            }
            total = widths.Sum();
            cx = w / 2;
            cy = cyPos;
            sy = cy + 150;
        }

        public double Time => anim ? Clock.Now() - t0 : SECS;
        public bool Done => Time >= SECS;

        /// <summary>Tk point sizes → pixels at 96 dpi (the Graphics is scaled for the screen).</summary>
        Font FontFor(int pt, bool bold = true)
        {
            if (!fonts.TryGetValue((pt, bold), out var f))
            {
                f = new Font(T.FontName, Math.Max(1, pt) * 96f / 72f, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
                fonts[(pt, bold)] = f;
            }
            return f;
        }

        static Color Mix(Color a, Color b, double k) => T.Mix(a, b, k);

        public void Draw(Graphics g)
        {
            double t = Time;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            // ---- state (splash_state)
            double? sweep = null;
            if (t >= 0.95 && t <= 1.55) sweep = -0.15 * total + (t - 0.95) / 0.6 * 1.3 * total;
            double underline = t > 0.85 ? Fx.Ease((t - 0.85) / 0.5) : 0.0;
            double? sparks = t >= 1.3 && t <= 1.9 ? (t - 1.3) / 0.6 : (double?)null;
            double glow = t > 0 ? Fx.Ease(t / 1.0) * (0.85 + 0.15 * Math.Sin(Math.Max(0.0, t - 1.0) * 4)) : 0.0;
            int sub = (int)(Math.Max(0.0, t - 1.15) / 0.03);

            if (glow > 0)
            {
                for (int j = 0; j < 10; j++)
                {
                    double r = 1.0 - j * 0.07, k = 0.03 + j * 0.022;
                    double rx = total * 0.78 * r, ry = 64 * r;
                    using var b = new SolidBrush(Mix(bg, accent, k * glow));
                    g.FillEllipse(b, (float)(cx - rx), (float)(cy - ry), (float)(rx * 2), (float)(ry * 2));
                }
            }
            // letters
            double x = cx - total / 2, xs = 0;
            using (var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                for (int i = 0; i < WORD.Length; i++)
                {
                    double wd = widths[i];
                    double p = (t - 0.07 * i) / 0.55;
                    double e = Fx.Back(p);
                    double lin = Math.Max(0.0, Math.Min(1.0, p));
                    double dy = (1 - e) * -70;
                    double scale = p < 1 ? 0.35 + 0.65 * e : 1.0;
                    double angle = (1 - lin) * (i % 2 == 0 ? 28 : -28);
                    double alpha = Math.Max(0.0, Math.Min(1.0, p * 2.2));
                    double cxl = xs + wd / 2;
                    double shine = 0;
                    if (sweep != null) shine = Math.Max(0.0, 1 - Math.Abs(cxl - sweep.Value) / (0.12 * total + 1));
                    var baseC = i < 5 ? textCol : accent;
                    var col = Mix(bg, baseC, alpha);
                    if (shine > 0) col = Mix(col, Color.White, shine * 0.85);
                    int sz = Math.Max(1, (int)Math.Round(size * Math.Max(0.05, scale)));
                    if (alpha > 0)
                    {
                        var st = g.Save();
                        g.TranslateTransform((float)(x + wd / 2), (float)(cy + dy));
                        g.RotateTransform((float)-angle);
                        using var b = new SolidBrush(col);
                        g.DrawString(WORD[i].ToString(), FontFor(sz), b, 0, 0, sf);
                        g.Restore(st);
                    }
                    x += wd;
                    xs += wd;
                }
            }
            // glowing beam line below — opens from the middle outwards
            double uy = cy + 30;
            if (underline > 0)
            {
                double half = (total / 2 + 24) * underline;
                foreach (var (wdt, k) in new[] { (9f, 0.85), (5f, 0.6), (3f, 0.25) })
                    LineR(g, Mix(accent, bg, k), wdt, cx - half, uy, cx + half, uy);
                LineR(g, Mix(accent, Color.White, 0.3), 2, cx - half, uy, cx + half, uy);
                if (sparks != null)
                {
                    double sp0 = sparks.Value;
                    foreach (int side in new[] { -1, 1 })
                    {
                        foreach (var (ang, spd) in new[] { (-0.5, 1.0), (0.0, 1.25), (0.5, 0.9), (-0.25, 0.7), (0.3, 1.1) })
                        {
                            double d = 8 + 46 * Fx.Ease(sp0) * spd;
                            double px = cx + side * (half + Math.Cos(ang) * d);
                            double py = uy + Math.Sin(ang) * d * 0.8;
                            double r = 2.6 * (1 - sp0) + 0.6;
                            using var b = new SolidBrush(Mix(Mix(accent, Color.White, 0.4), bg, sp0));
                            g.FillEllipse(b, (float)(px - r), (float)(py - r), (float)(r * 2), (float)(r * 2));
                        }
                    }
                }
            }
            if (sub > 0)
            {
                var text = subtitle.Substring(0, Math.Min(sub, subtitle.Length));
                using var b = new SolidBrush(muted);
                using var sf2 = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(text, FontFor(11, false), b, (float)cx, (float)(uy + 28), sf2);
            }
            Scene(g, t);
        }

        static void LineR(Graphics g, Color c, float w, double x1, double y1, double x2, double y2)
        {
            using var p = new Pen(c, w) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(p, (float)x1, (float)y1, (float)x2, (float)y2);
        }

        void Scene(Graphics g, double t)
        {
            // scene_state
            double vis = Fx.Ease((t - 1.0) / 0.35);
            int phase = 0;
            double u = 0;
            double? tap = null, packet = null, act = null;
            double cap = 0;
            foreach (var (ph, start) in new[] { (1, 1.35), (2, 2.25) })
            {
                if ((start <= t && t < start + 0.9) || (ph == 2 && t >= start + 0.9))
                {
                    u = Math.Min(1.0, (t - start) / 0.9);
                    phase = ph;
                    tap = u < 0.18 ? u / 0.18 : (double?)null;
                    packet = u >= 0.12 ? Fx.Ease((u - 0.12) / 0.43) : (double?)null;
                    act = u >= 0.5 ? (u - 0.5) / 0.5 : (double?)null;
                    cap = Math.Min(1.0, Math.Min(u / 0.12, (1.0 - u) / 0.1 + (ph == 2 ? 1.0 : 0.0)));
                }
            }
            if (vis <= 0) return;
            var acc = accent;
            double s = 52;
            double px_ = cx - 120, pcx = cx + 120;
            var dim = Mix(bg, acc, 0.45 * vis);
            bool srcPhone = phase == 1;
            bool hiPhone = phase == 2 && act != null;
            bool hiPc = phase == 1 && act != null;
            double pw = s * 0.52, ph_ = s * 0.92;
            var pcol = (hiPhone || (srcPhone && u < 0.5)) ? Mix(bg, acc, vis) : dim;
            using (var p = new Pen(pcol, 2))
            {
                g.DrawRectangle(p, (float)(px_ - pw / 2), (float)(sy - ph_ / 2), (float)pw, (float)ph_);
                g.DrawLine(p, (float)(px_ - pw * 0.18), (float)(sy + ph_ * 0.38), (float)(px_ + pw * 0.18), (float)(sy + ph_ * 0.38));
            }
            double mw = s * 1.1, mh = s * 0.7;
            double mt = sy - mh / 2 - s * 0.1;
            var ccol = (hiPc || (!srcPhone && phase != 0 && u < 0.5)) ? Mix(bg, acc, vis) : dim;
            using (var p = new Pen(ccol, 2))
            {
                g.DrawRectangle(p, (float)(pcx - mw / 2), (float)mt, (float)mw, (float)mh);
                g.DrawLine(p, (float)pcx, (float)(mt + mh), (float)pcx, (float)(mt + mh + s * 0.16));
                g.DrawLine(p, (float)(pcx - mw * 0.22), (float)(mt + mh + s * 0.18), (float)(pcx + mw * 0.22), (float)(mt + mh + s * 0.18));
            }
            double a = px_ + pw / 2 + 10, bpos = pcx - mw / 2 - 10;
            using (var p = new Pen(Mix(bg, acc, 0.18 * vis), 2) { DashPattern = new[] { 2f, 3f } })
                g.DrawLine(p, (float)a, (float)sy, (float)bpos, (float)sy);
            if (phase == 0) return;
            // 1) touch / click ripple at the source
            double sx = srcPhone ? px_ : pcx;
            double syy = srcPhone ? sy : mt + mh / 2;
            if (tap != null)
            {
                double q = tap.Value;
                double r = 4 + 16 * Fx.Ease(q);
                using (var p = new Pen(Mix(Mix(acc, Color.White, 0.4), bg, q), 2))
                    g.DrawEllipse(p, (float)(sx - r), (float)(syy - r), (float)(r * 2), (float)(r * 2));
                using var b = new SolidBrush(Mix(Color.White, bg, q));
                g.FillEllipse(b, (float)(sx - 3), (float)(syy - 3), 6, 6);
            }
            // 2) signal line: from source to target
            if (packet != null)
            {
                double p = packet.Value;
                double x1 = srcPhone ? a : bpos, x2 = srcPhone ? bpos : a;
                double head = x1 + (x2 - x1) * p;
                double fade = u < 0.75 ? 0.0 : (u - 0.75) / 0.25;
                foreach (var (wd, k) in new[] { (7f, 0.75), (4f, 0.45) })
                    LineR(g, Mix(Mix(acc, bg, k), bg, fade), wd, x1, sy, head, sy);
                LineR(g, Mix(Mix(acc, Color.White, 0.3), bg, fade), 2, x1, sy, head, sy);
                if (p < 1)
                {
                    foreach (var (r, k) in new[] { (7.0, 0.6), (3.0, 0.0) })
                    {
                        using var b = new SolidBrush(Mix(Mix(acc, Color.White, 0.5), bg, k));
                        g.FillEllipse(b, (float)(head - r), (float)(sy - r), (float)(r * 2), (float)(r * 2));
                    }
                }
                int d = srcPhone ? 1 : -1;
                double ax = x2 - d * 2;
                using var pen = new Pen(Mix(acc, bg, fade * 0.8), 2) { LineJoin = LineJoin.Round };
                g.DrawLines(pen, new[]
                {
                    new PointF((float)(ax - d * 9), (float)(sy - 6)), new PointF((float)ax, (float)sy),
                    new PointF((float)(ax - d * 9), (float)(sy + 6)),
                });
            }
            // 3) action at the target
            if (act != null)
            {
                double q = act.Value;
                if (srcPhone)
                {
                    double k = Fx.Ease(Math.Min(1.0, q / 0.6));
                    double x = pcx - mw * 0.25 + mw * 0.4 * k;
                    double y = mt + mh * 0.3 + mh * 0.35 * k;
                    var col = Mix(Color.White, bg, Math.Max(0.0, (q - 0.85) / 0.15));
                    var pts = new[]
                    {
                        new PointF((float)x, (float)y), new PointF((float)x, (float)(y + 13)), new PointF((float)(x + 3.5), (float)(y + 9.5)),
                        new PointF((float)(x + 6.5), (float)(y + 15)), new PointF((float)(x + 8.5), (float)(y + 14)),
                        new PointF((float)(x + 5.5), (float)(y + 8.5)), new PointF((float)(x + 10), (float)(y + 8.5)),
                    };
                    using (var b = new SolidBrush(col)) g.FillPolygon(b, pts);
                    using (var p = new Pen(Mix(bg, col, 0.5))) g.DrawPolygon(p, pts);
                    if (q > 0.6)
                    {
                        double cq = (q - 0.6) / 0.4;
                        double r = 3 + 12 * Fx.Ease(cq);
                        using var p = new Pen(Mix(acc, bg, cq), 2);
                        g.DrawEllipse(p, (float)(x - r), (float)(y - r), (float)(r * 2), (float)(r * 2));
                    }
                }
                else
                {
                    double k = Fx.Ease(Math.Min(1.0, q / 0.7));
                    double y0 = sy + ph_ * 0.25;
                    double y = y0 - ph_ * 0.45 * k;
                    var col = Mix(Mix(acc, Color.White, 0.5), bg, Math.Max(0.0, (q - 0.8) / 0.2));
                    LineR(g, Mix(acc, bg, 0.55 + 0.45 * Math.Max(0.0, (q - 0.6) / 0.4)), 3, px_, y0, px_, y);
                    using var b = new SolidBrush(col);
                    g.FillEllipse(b, (float)(px_ - 5), (float)(y - 5), 10, 10);
                }
            }
            // 4) caption
            double capv = Math.Max(0.0, Math.Min(1.0, cap)) * vis;
            if (capv > 0)
            {
                using var b = new SolidBrush(Mix(bg, acc, capv));
                using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                g.DrawString(captions[phase - 1], FontFor(10), b, (float)cx, (float)(sy + 52), sf);
            }
        }
    }

    /// <summary>The short welcome window on startup: SamirBeam — made by Samir (fades in, click to skip).</summary>
    sealed class SplashForm : Form
    {
        const int W = 460, H = 390;
        readonly SplashAnim anim;
        readonly System.Windows.Forms.Timer timer;
        readonly Action onDone;
        readonly double start = Clock.Now();
        readonly double total;
        bool finished;

        public SplashForm(Action onDone)
        {
            this.onDone = onDone;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = T.Bg;
            DoubleBuffered = true;
            Opacity = 0;
            Size = new Size(T.D(W), T.D(H));
            var wa = System.Windows.Forms.Screen.PrimaryScreen.WorkingArea;
            Location = new Point(wa.X + (wa.Width - Width) / 2, wa.Y + (wa.Height - Height) / 2);
            anim = new SplashAnim(W - 2, H - 40, T.Bg, T.Text, T.Accent, T.Muted,
                                  L.T("Uzaqdan idarə, bir toxunuşla", "Remote control, one tap away"), 72);
            total = Fx.AnimOn ? SplashAnim.SECS + 0.3 : 0.7;
            timer = new System.Windows.Forms.Timer { Interval = 16 };
            timer.Tick += (s, e) => Step();
            MouseClick += (s, e) => Finish();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Fx.Play(Fx.OPEN);
            timer.Start();
        }

        void Step()
        {
            double el = Clock.Now() - start;
            if (Opacity < 1) Opacity = Math.Min(1.0, el / 0.17);
            Invalidate();
            if (el >= total) Finish();
        }

        void Finish()
        {
            if (finished) return;
            finished = true;
            timer.Stop();
            try { onDone?.Invoke(); } catch (Exception ex) { Log.Error("splash: " + ex.Message); }
            Close();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(T.Bg);
            g.ScaleTransform(T.Scale, T.Scale);
            using (var p = new Pen(T.AccentLine)) g.DrawRectangle(p, 0, 0, W - 1, H - 1);
            var st = g.Save();
            g.TranslateTransform(1, 1);
            anim.Draw(g);
            g.Restore(st);
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var f = new Font(T.FontName, 8 * 96f / 72f, FontStyle.Regular, GraphicsUnit.Pixel);
            using var b = new SolidBrush(T.Gray);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(L.T("Samir tərəfindən hazırlanıb", "Made by Samir"), f, b, W / 2f, H - 20, sf);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) timer.Dispose();
            base.Dispose(disposing);
        }
    }
}
