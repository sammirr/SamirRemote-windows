// Host side: accepts connections to this computer (port of app/host.py — same messages, same order, same rules).
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace SamirBeam
{
    interface IHostCallbacks
    {
        void SessionStarted(string name, string ip);
        void SessionEnded(string name);
        // called on a network thread; blocks until answered. canTrust: offer "Trust this device" (trust = ticked)
        bool AskApproval(string name, string ip, bool canTrust, out bool trust);
        void TrustedConnected(string name) { }           // a trusted device connected without password/approval
        void Clipboard(string text);
        void FilesReceived(string folder, int count, List<string> errors);
        void Log(string msg);
    }

    sealed class HostServer
    {
        const int FailLimit = 5;
        const double FailWindow = 300;

        readonly Func<HostSettings> getSettings;
        readonly IHostCallbacks cb;
        public int Port { get; }
        Socket listener;
        volatile bool running;
        internal volatile Session session;
        internal readonly object SessionLock = new object();
        readonly Dictionary<string, List<double>> fails = new Dictionary<string, List<double>>();

        internal IHostCallbacks Cb => cb;
        internal HostSettings Settings => getSettings();

        public HostServer(Func<HostSettings> getSettings, IHostCallbacks cb, int port)
        {
            this.getSettings = getSettings;
            this.cb = cb;
            Port = port;
        }

        // ------------------------------------------------ start / stop
        public void Start()
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                s.ExclusiveAddressUse = true;           // nobody else may steal the port
                s.Bind(new IPEndPoint(IPAddress.Any, Port));
                s.Listen(8);
            }
            catch
            {
                s.Dispose();
                throw;
            }
            listener = s;
            running = true;
            new Thread(AcceptLoop) { IsBackground = true, Name = "host-accept" }.Start();
        }

        public void Stop()
        {
            running = false;
            try { listener?.Close(); } catch { }
            listener = null;
            Kick(notify: false);         // the program is closing/restarting — let the client come back by itself
        }

        /// <summary>notify=true: the client is told "ended on purpose" — it doesn't auto-reconnect.</summary>
        public void Kick(bool notify = true)
        {
            var s = session;
            if (s == null) return;
            s.Kicked = notify;
            if (notify)
            {
                var t = new Thread(() =>
                {
                    try
                    {
                        s.Ch.Send('X', new JsonObject
                        {
                            ["code"] = "kicked",
                            ["msg"] = L.T("Qarşı tərəf bağlantını kəsdi.", "The other side ended the connection."),
                        });
                    }
                    catch { }
                }) { IsBackground = true, Name = "kick" };
                t.Start();
                t.Join(1500);           // a frozen network must not hold the UI
            }
            s.Ch.Close();
        }

        public void PushClipboard(string text)
        {
            var s = session;
            if (s == null || !s.Alive) return;
            try { s.Ch.Send('C', text); } catch { }
        }

        public string ActiveName => session?.Name;

        /// <summary>A reconnect from the same address: the old session is almost always dead — close it so "busy" doesn't appear.</summary>
        void EvictStale(string ip)
        {
            var s = session;
            if (s == null || s.Ip != ip) return;
            cb.Log($"Closing the old session (reconnect): {s.Name} ({ip})");
            s.Evicted = true;
            s.Alive = false;
            s.Ch.Close();
            for (int i = 0; i < 60; i++)
            {
                if (session != s) return;
                Thread.Sleep(25);
            }
            lock (SessionLock)
            {
                if (session == s) session = null;
            }
        }

        // ------------------------------------------------ against password guessing
        void NoteFail(string ip)
        {
            lock (fails)
            {
                if (!fails.TryGetValue(ip, out var l)) fails[ip] = l = new List<double>();
                l.Add(Clock.Now());
            }
        }

        bool Blocked(string ip)
        {
            double now = Clock.Now();
            lock (fails)
            {
                if (!fails.TryGetValue(ip, out var l)) return false;
                l.RemoveAll(t => now - t >= FailWindow);
                return l.Count >= FailLimit;
            }
        }

        // ------------------------------------------------ accept
        void AcceptLoop()
        {
            while (running)
            {
                Socket conn;
                try { conn = listener.Accept(); }
                catch { break; }
                new Thread(() => Handle(conn)) { IsBackground = true, Name = "host-conn" }.Start();
            }
        }

        static void SetKeepAlive(Socket s)
        {
            // detect a dead client within ~20 s (the Windows default is 2 HOURS)
            try { s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true); } catch { return; }
            try
            {
                s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
                s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
                s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 4);
            }
            catch { }
        }

        static JsonObject Err(string code, string msg) => new JsonObject { ["code"] = code, ["msg"] = msg };

        static string Busy => L.T("Bu kompüter hazırda başqa bağlantıdadır.", "This computer is busy with another connection.");

        /// <summary>A plain connection when TLS is required: answer only the "P" status query, reject the rest.</summary>
        void PlainProbeOnly(Socket conn)
        {
            var ch = new BeamChannel(conn, new NetworkStream(conn, ownsSocket: false), 65536, false);
            try
            {
                ch.SetReadTimeout(10000);
                var st = getSettings();
                ch.Send('N', new JsonObject
                {
                    ["v"] = AppInfo.ProtoVersion, ["nonce"] = Hex.Of(RandomNumberGenerator.GetBytes(32)), ["salt"] = "",
                    ["need_pw"] = false, ["ask"] = false, ["name"] = st.Name, ["tls_required"] = true,
                });
                var (kind, _) = ch.Recv();
                if (kind == 'P')
                    ch.Send('p', new JsonObject { ["name"] = st.Name, ["busy"] = session != null });
                else
                    ch.Send('X', Err("tls_required", L.T("Bu kompüter yalnız şifrəli (TLS) qoşulma qəbul edir. Proqramını yenilə.",
                                                         "This computer only accepts encrypted (TLS) connections. Update your app.")));
            }
            catch { }
            finally { ch.Close(); }
        }

        void Handle(Socket conn)
        {
            string ip = (conn.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
            if (ip.StartsWith("::ffff:")) ip = ip.Substring(7);
            SetKeepAlive(conn);
            BeamChannel ch;
            // --- opportunistic TLS: the first byte 0x16 = TLS ClientHello ---
            try
            {
                var first = new byte[1];
                int n = 0;
                conn.ReceiveTimeout = 3000;     // on a slow network the hello can arrive late
                try { n = conn.Receive(first, 0, 1, SocketFlags.Peek); }
                catch (SocketException) { n = 0; }
                conn.ReceiveTimeout = 0;
                bool wantTls = n == 1 && first[0] == Tls.TlsHello;
                if (wantTls)
                {
                    var ssl = Tls.WrapServer(conn);
                    ch = new BeamChannel(conn, ssl, AppInfo.ServerMaxMsg, true);
                }
                else if (getSettings().TlsRequired)
                {
                    PlainProbeOnly(conn);       // the phone checks its status unencrypted — answer it, reject the rest
                    return;
                }
                else
                {
                    ch = new BeamChannel(conn, new NetworkStream(conn, ownsSocket: false), AppInfo.ServerMaxMsg, false);
                }
            }
            catch (Exception ex)
            {
                if (ex is AuthenticationException || ex is IOException)
                    Log.Error($"TLS handshake failed ({ip}): {ex.Message}");
                try { conn.Dispose(); } catch { }
                return;
            }

            try
            {
                ch.SetReadTimeout(120000);
                var st = getSettings();
                string mode = st.Mode ?? AppInfo.ModePassword;
                bool needPw = mode == AppInfo.ModePassword || mode == AppInfo.ModeBoth;
                bool ask = mode == AppInfo.ModeAsk || mode == AppInfo.ModeBoth;
                var nonce = RandomNumberGenerator.GetBytes(32);
                var salt = st.Salt ?? Array.Empty<byte>();
                bool trustOn = st.TrustEnabled && st.Trust != null && !string.IsNullOrEmpty(st.Hid);
                var hello = new JsonObject
                {
                    ["v"] = AppInfo.ProtoVersion, ["nonce"] = Hex.Of(nonce), ["salt"] = Hex.Of(salt),
                    ["need_pw"] = needPw, ["ask"] = ask, ["name"] = st.Name,
                };
                if (trustOn)
                {
                    hello["trust"] = true;              // trusted devices (Trust.cs) — old clients ignore it
                    hello["hid"] = st.Hid;
                }
                ch.Send('N', hello);
                var (kind, data) = ch.Recv();
                if (kind == 'P')                      // live status check
                {
                    ch.Send('p', new JsonObject { ["name"] = st.Name, ["busy"] = session != null });
                    return;
                }
                if (kind != 'A') return;
                var req = J.Parse(data);
                string clientName = J.Str(req, "name", null);
                if (string.IsNullOrEmpty(clientName)) clientName = ip;
                if (clientName.Length > 64) clientName = clientName.Substring(0, 64);
                if (J.Long(req, "v", 2) < AppInfo.ProtoVersion)
                {
                    ch.Send('X', Err("old_client", L.T("Sənin SamirBeam-un köhnədir — qarşıda yeni versiya var. Öz proqramını da yenilə.",
                                                       "Your SamirBeam is outdated — the other side has a newer version. Update yours too.")));
                    return;
                }
                if (Blocked(ip))
                {
                    ch.Send('X', Err("blocked", L.T("Çox səhv cəhd edildi. 5 dəqiqə sonra yenidən yoxla.", "Too many wrong attempts. Try again in 5 minutes.")));
                    return;
                }
                var trust = trustOn ? TrustCheck.Evaluate(req, Hex.Of(nonce), st.Hid, st.Trust, st.TrustDays) : new TrustCheck();
                bool pwChecked = false;
                if (needPw && !trust.Trusted && trust.TriedTrustOnly)
                {
                    // "I'm trusted" without a password, but this computer doesn't trust it (removed / expired /
                    // trust turned off): not a wrong password — the client asks the password now
                    cb.Log($"Not a trusted device (any more): {clientName} ({ip})");
                    ch.Send('X', Err("trust_revoked", L.T("Bu cihaz artıq etibarlı deyil — şifrə ilə qoşul.",
                                                          "This device is no longer trusted — connect with the password.")));
                    return;
                }
                if (needPw && !trust.Trusted)
                {
                    pwChecked = true;
                    if (st.Key == null)
                    {
                        ch.Send('X', Err("no_pw", L.T("Bu kompüterdə hələ şifrə təyin edilməyib.", "No password has been set on this computer yet.")));
                        return;
                    }
                    if (!Auth.CheckMac(st.Key, nonce, J.Str(req, "mac", "")))
                    {
                        NoteFail(ip);
                        cb.Log($"Wrong password: {clientName} ({ip})");
                        Thread.Sleep(1500);
                        ch.Send('X', Err("bad_pw", L.T("Şifrə səhvdir.", "Wrong password.")));
                        return;
                    }
                }
                EvictStale(ip);
                if (session != null)
                {
                    ch.Send('X', Err("busy", Busy));
                    return;
                }
                bool trustNow = false;
                bool viaTrust = trust.Trusted;               // came in as an already trusted device
                if (ask && !(trust.Trusted && st.TrustSkipAsk))
                {
                    ch.Send('Q', new JsonObject());
                    if (!cb.AskApproval(clientName, ip, trust.Valid && !trust.Trusted, out bool trustIt))
                    {
                        cb.Log($"Rejected: {clientName} ({ip})");
                        ch.Send('X', Err("rejected", L.T("Qarşı tərəf qoşulmanı rədd etdi.", "The other side declined the connection.")));
                        return;
                    }
                    trustNow = trustIt;
                }
                // remember the device: ticked in "Allow", or the client asked for it AND proved the password
                if (trust.Valid && !trust.Trusted && (trustNow || (trust.Requested && pwChecked)))
                {
                    st.Trust.Add(trust.DevId, trust.PubHex, clientName, trust.Kind, ip);
                    trust.Trusted = true;
                    cb.Log($"Trusted device added: {clientName} ({ip})");
                }
                else if (trust.Trusted)
                    st.Trust.Touch(trust.DevId, clientName, ip);
                Session sess;
                lock (SessionLock)
                {
                    if (session != null)
                    {
                        ch.Send('X', Err("busy", Busy));
                        return;
                    }
                    sess = new Session(this, ch, clientName, ip, st.Inbox) { Trusted = trust.Trusted, ViaTrust = viaTrust };
                    session = sess;
                }
                ch.SetReadTimeout(0);
                sess.Run();
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is SocketException || ex is ObjectDisposedException || ex is ProtocolException))
                    Log.Error($"connection error ({ip}): {ex}");
            }
            finally
            {
                ch.Close();
            }
        }
    }

    sealed class Session
    {
        const int MaxList = 5000;
        const double PingTimeout = 20.0;     // nothing from a heartbeat-sending client for this long → it's dead
        const int CaptureRetryMs = 500;
        public const string CancelledErr = "ləğv edildi";      // wire token for a cancelled transfer — kept for compatibility

        readonly HostServer srv;
        public readonly BeamChannel Ch;
        public readonly string Name, Ip;
        readonly string inbox;
        public volatile bool Alive = true;
        public volatile bool Kicked, Evicted;
        public bool Trusted;                 // the client is trusted now (told to the client in "H")
        public bool ViaTrust;                // it connected without password/approval because it was trusted
        volatile bool idleTimeout;
        Exception endReason;
        readonly double startedAt = Clock.Now();

        volatile string preset = "auto";
        volatile FrameCfg cfg = Quality.Presets["high"];
        readonly AutoQuality auto = new AutoQuality();
        readonly object viewLock = new object();
        (int W, int H)? view;
        uint seq;
        readonly FlowWindow flow = new FlowWindow();
        readonly object flowLock = new object();
        readonly RateMeter fpsMeter = new RateMeter(), byteMeter = new RateMeter();
        double capMs, encMs;
        volatile int capErr;
        volatile bool pingSeen;
        int badEvents;
        List<MonitorInfo> monitors = new List<MonitorInfo>();
        volatile int monIndex = 1;
        volatile bool force;
        InputInjector input;

        sealed class Upload
        {
            public FileStream Fh;
            public string Part, Final, Rel, Err;
            public long Size, Got;
        }

        readonly Dictionary<long, Upload> uploads = new Dictionary<long, Upload>();
        int batchCount;
        List<string> batchErrors = new List<string>();
        readonly HashSet<string> cancelled = new HashSet<string>();
        uint fidCounter;
        readonly object fidLock = new object();

        public Session(HostServer srv, BeamChannel ch, string name, string ip, string inbox)
        {
            this.srv = srv;
            Ch = ch;
            Name = name;
            Ip = ip;
            this.inbox = string.IsNullOrEmpty(inbox) ? Settings.DefaultInbox : inbox;
        }

        // ------------------------------------------------ main loop
        public void Run()
        {
            srv.Cb.SessionStarted(Name, Ip);
            if (ViaTrust) srv.Cb.TrustedConnected(Name);
            srv.Cb.Log($"Connected: {Name} ({Ip})");
            try
            {
                input = new InputInjector();
                monitors = Monitors.List();
                if (monitors.Count < 2) monIndex = 0;
                if (monIndex >= monitors.Count) monIndex = 0;
                Ch.Send('H', ScreenInfo());
                new Thread(StreamLoop) { IsBackground = true, Name = "host-stream" }.Start();
                new Thread(Heartbeat) { IsBackground = true, Name = "host-heartbeat" }.Start();
                while (true)
                {
                    var (kind, data) = Ch.Recv();
                    Dispatch(kind, data);
                }
            }
            catch (Exception ex)
            {
                endReason = ex;
            }
            finally
            {
                Alive = false;
                LogEnd();
                try { input?.ReleaseAll(); } catch { }
                AbortUploads();
                lock (srv.SessionLock)
                {
                    if (srv.session == this) srv.session = null;
                }
                srv.Cb.Log($"Disconnected: {Name}");
                if (srv.session == null) srv.Cb.SessionEnded(Name);   // a new session may already have started
            }
        }

        void LogEnd()
        {
            var ex = endReason;
            string why;
            if (Evicted) why = "the same device reconnected — old session closed";
            else if (Kicked) why = "\"Disconnect\" was pressed on this computer";
            else if (idleTimeout) why = "client sent nothing for 20 s (network froze or the client shut down)";
            else if (ex == null || (ex is IOException && ex.Message.Contains("connection lost"))) why = "the client closed the connection";
            else if (ex is IOException || ex is SocketException || ex is ObjectDisposedException)
                why = "connection dropped suddenly (Wi-Fi/mobile changed, router or client went away): " + ex.Message;
            else why = ex.ToString();
            Log.Error($"Session ended: {Name} ({Ip}), lasted {Clock.Now() - startedAt:F0} s — {why}");
        }

        JsonObject ScreenInfo()
        {
            var mons = new JsonArray();
            foreach (var m in monitors) mons.Add((JsonNode)new JsonObject { ["w"] = m.Width, ["h"] = m.Height });
            var cur = monitors[monIndex];
            return new JsonObject
            {
                ["monitors"] = mons, ["monitor"] = monIndex, ["w"] = cur.Width, ["h"] = cur.Height, ["name"] = srv.Settings.Name,
                ["trusted"] = Trusted,
            };
        }

        void Dispatch(char kind, byte[] data)
        {
            try
            {
                DispatchInner(kind, data);
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException)
            {
                if (Ch.Closed) throw;                    // the network really broke — the session ends
                Bad(kind, ex);                            // a file/IO error of one event must not kill the session
            }
            catch (Exception ex)
            {
                Bad(kind, ex);                            // one unusual event must not kill the whole session
            }
        }

        void Bad(char kind, Exception ex)
        {
            badEvents++;
            if (badEvents <= 5) Log.Error($"{Name}: event error ('{kind}'): {ex.Message}");
        }

        void DispatchInner(char kind, byte[] data)
        {
            switch (kind)
            {
                case 'a':
                    if (data.Length >= 4) OnAck(BinaryPrimitives.ReadUInt32BigEndian(data));
                    break;
                case 'E': Apply(J.Parse(data)); break;
                case 'u':
                    if (data.Length < 4) throw new ProtocolException("bad chunk");
                    UploadChunk(BinaryPrimitives.ReadUInt32BigEndian(data), data, 4);
                    break;
                case 'C':
                    srv.Cb.Clipboard(Encoding.UTF8.GetString(data));
                    break;
                case 'U': UploadBegin(J.Parse(data)); break;
                case 'V': UploadEnd(J.Parse(data)); break;
                case 'B': UploadBatchDone(J.Parse(data)); break;
                case 'L': ListDir(J.Parse(data)); break;
                case 'G':
                    {
                        var req = J.Parse(data);
                        new Thread(() => Download(req)) { IsBackground = true, Name = "host-download" }.Start();
                        break;
                    }
                case 'K':
                    {
                        var id = ReqId(J.Parse(data));
                        lock (cancelled) cancelled.Add(id);
                        break;
                    }
            }
        }

        /// <summary>The "req" id as a comparable string (it may be a number or a string on the wire).</summary>
        static string ReqId(JsonObject o) => o["req"]?.ToJsonString() ?? "null";

        // ------------------------------------------------ screen
        FrameCfg FrameCfgNow() => preset == "auto" ? auto.Cfg : cfg;

        void OnAck(uint s)
        {
            double? rtt;
            lock (flowLock) rtt = flow.OnAck(s);
            if (rtt != null && preset == "auto")
                lock (flowLock) auto.OnRtt(rtt.Value);
        }

        JsonObject Stats()
        {
            double? rtt;
            int lvl;
            lock (flowLock) { rtt = flow.Rtt; lvl = auto.Level; }
            return new JsonObject
            {
                ["rtt"] = rtt.HasValue ? (int?)(int)(rtt.Value * 1000) : null,
                ["fps"] = Math.Round(fpsMeter.Rate(), 1),
                ["kbps"] = (int)(byteMeter.Rate() / 1024),
                ["lvl"] = preset == "auto" ? (int?)(lvl + 1) : null,
                ["lvls"] = Quality.AutoLevels.Length,
                ["cap"] = Math.Round(capMs, 1),
                ["enc"] = Math.Round(encMs, 1),
                ["cap_err"] = capErr,
                ["fg_admin"] = Elevation.ForegroundBlocked(),
            };
        }

        /// <summary>Screen stream. A capture error (lock screen, UAC, monitor change) does NOT kill the session —
        /// capture is reopened, stats keep going, and the stream recovers when the screen comes back.</summary>
        void StreamLoop()
        {
            var enc = new FrameEncoder();
            int sentIdx = -1;
            byte[] buf = null;
            try
            {
                while (Alive)
                {
                    ScreenCapture cap;
                    try { cap = new ScreenCapture(); }
                    catch (Exception ex)
                    {
                        CaptureFailed(ex);
                        Thread.Sleep(CaptureRetryMs);
                        continue;
                    }
                    try
                    {
                        RefreshMonitors();
                        enc.Reset();
                        while (Alive)
                        {
                            bool ok;
                            lock (flowLock) ok = flow.CanSend();
                            if (!ok)
                            {
                                Thread.Sleep(3);
                                continue;
                            }
                            double t0 = Clock.Now();
                            var c = FrameCfgNow();
                            int idx = monIndex;
                            if (idx >= monitors.Count) idx = monIndex = 0;
                            if (force || idx != sentIdx)
                            {
                                enc.Reset();
                                force = false;
                                sentIdx = idx;
                            }
                            var m = monitors[idx];
                            try
                            {
                                cap.Grab(m, ref buf);
                            }
                            catch (Exception ex)
                            {
                                CaptureFailed(ex);
                                break;                       // reopen the capture
                            }
                            if (capErr != 0)
                            {
                                capErr = 0;
                                enc.Reset();                 // the screen is back — send a full frame
                            }
                            double t1 = Clock.Now();
                            (int W, int H)? v;
                            lock (viewLock) v = view;
                            var outp = enc.Encode(m.Width, m.Height, ref buf, c, v);
                            double t2 = Clock.Now();
                            capMs = 0.9 * capMs + 0.1 * (t1 - t0) * 1000;
                            if (outp != null)
                            {
                                encMs = 0.9 * encMs + 0.1 * (t2 - t1) * 1000;
                                var (fw, fh, patches) = outp.Value;
                                uint s = ++seq;
                                var packed = FrameEncoder.Pack(s, fw, fh, patches);
                                lock (flowLock) flow.OnSent(s, packed.Length);
                                Ch.Send('F', packed);
                                fpsMeter.Add();
                                byteMeter.Add(packed.Length);
                            }
                            double wait = 1.0 / Math.Max(1, c.Fps) - (Clock.Now() - t0);
                            if (wait > 0) Thread.Sleep((int)(wait * 1000));
                        }
                    }
                    finally
                    {
                        cap.Dispose();
                    }
                    if (Alive) Thread.Sleep(CaptureRetryMs);
                }
            }
            catch (Exception ex)
            {
                if (!(ex is IOException || ex is SocketException || ex is ObjectDisposedException))
                    Log.Error($"{Name}: stream error: {ex}");
                Ch.Close();                                   // only a NETWORK (or fatal) error closes the session
            }
        }

        /// <summary>Stats ("S" = heartbeat) every second from a separate thread, so a slow capture/encode never looks "dead".
        /// Also: a client that sent nothing for 20 s is dead → release the session.</summary>
        void Heartbeat()
        {
            while (Alive)
            {
                Thread.Sleep(1000);
                if (!Alive) return;
                try
                {
                    if (pingSeen && Ch.Idle > PingTimeout)
                    {
                        idleTimeout = true;
                        Log.Error($"{Name}: client sent nothing for {PingTimeout:F0} s — closing the session");
                        Alive = false;
                        Ch.Close();
                        return;
                    }
                    Ch.Send('S', Stats());
                }
                catch
                {
                    Alive = false;
                    Ch.Close();
                    return;
                }
            }
        }

        void CaptureFailed(Exception ex)
        {
            int n = ++capErr;
            if (n == 1 || n == 20 || n % 600 == 0) Log.Error($"Screen capture error ({n}): {ex.Message}");
        }

        void RefreshMonitors()
        {
            List<MonitorInfo> mons;
            try { mons = Monitors.List(); }
            catch { return; }
            if (mons.Count == 0 || Monitors.Same(mons, monitors)) return;
            monitors = mons;
            if (monIndex >= mons.Count) monIndex = mons.Count < 2 ? 0 : 1;
            var cur = mons[monIndex];
            force = true;
            try
            {
                Ch.Send('R', new JsonObject { ["monitor"] = monIndex, ["w"] = cur.Width, ["h"] = cur.Height });
            }
            catch { }
        }

        // ------------------------------------------------ mouse / keyboard / settings
        void Apply(JsonObject e)
        {
            string t = J.Str(e, "t", "");
            if (t == "ping")                 // the client says "I'm here" (every 3 s)
            {
                pingSeen = true;
                return;
            }
            if (t == "cfg")
            {
                string p = J.Str(e, "preset", null);
                if (p != null && (p == "auto" || Quality.Presets.ContainsKey(p)))
                {
                    preset = p;
                    if (p != "auto") cfg = Quality.Presets[p];
                    force = true;
                }
                if (e["view"] is JsonArray va && va.Count == 2 && J.IsInt(va[0], out long vw) && J.IsInt(va[1], out long vh))
                {
                    lock (viewLock) view = ((int)Math.Clamp(vw, 64, 8192), (int)Math.Clamp(vh, 64, 8192));
                    force = true;
                }
                if (J.Has(e, "monitor") && J.IsInt(e["monitor"], out long mi) && mi >= 0 && mi < monitors.Count)
                {
                    monIndex = (int)mi;
                    force = true;
                    var cur = monitors[(int)mi];
                    Ch.Send('R', new JsonObject { ["monitor"] = (int)mi, ["w"] = cur.Width, ["h"] = cur.Height });
                }
                return;
            }
            var inp = input;
            if (inp == null) return;
            if ((t == "move" || t == "down" || t == "up") && J.Has(e, "x") && J.Has(e, "y"))
            {
                var mons = monitors;
                int idx = monIndex;
                if (idx >= mons.Count) idx = 0;
                var m = mons[idx];
                double fx = Math.Clamp(J.Dbl(e, "x"), 0.0, 1.0), fy = Math.Clamp(J.Dbl(e, "y"), 0.0, 1.0);
                int x = m.Left + (int)(fx * (m.Width - 1));
                int y = m.Top + (int)(fy * (m.Height - 1));
                inp.Move(x, y);
            }
            switch (t)
            {
                case "down": inp.Button(J.Str(e, "b", null), true); break;
                case "up": inp.Button(J.Str(e, "b", null), false); break;
                case "scroll": inp.Scroll((int)J.Long(e, "dy", 0)); break;
                case "kd": inp.KeyEvent(true, J.Str(e, "special", null), J.Str(e, "ch", null)); break;
                case "ku": inp.KeyEvent(false, J.Str(e, "special", null), J.Str(e, "ch", null)); break;
            }
        }

        // ------------------------------------------------ file upload (client → here)
        void UploadBegin(JsonObject h)
        {
            long fid = J.Long(h, "fid", -1);
            string rel = J.Str(h, "rel", "");
            try
            {
                long size = J.Long(h, "size", 0);
                if (size < 0) throw new ArgumentException(L.T("səhv ölçü", "invalid size"));
                Directory.CreateDirectory(inbox);
                var final = SafePath.Join(inbox, rel);
                var part = SafePath.Unique(final + ".part");
                var fh = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
                uploads[fid] = new Upload { Fh = fh, Part = part, Final = final, Size = size, Rel = rel };
            }
            catch (Exception ex)
            {
                uploads[fid] = new Upload { Err = ex.Message, Rel = rel };
            }
        }

        void UploadChunk(uint fid, byte[] data, int offset)
        {
            if (!uploads.TryGetValue(fid, out var u) || u.Fh == null) return;
            try
            {
                int len = data.Length - offset;
                u.Got += len;
                if (u.Got > u.Size) throw new IOException(L.T("fayl gözləniləndən böyükdür", "file is larger than expected"));
                u.Fh.Write(data, offset, len);
            }
            catch (Exception ex)
            {
                UploadFail(u, ex.Message);
            }
        }

        static void UploadFail(Upload u, string err)
        {
            u.Err = err;
            if (u.Fh != null)
            {
                try { u.Fh.Dispose(); } catch { }
                u.Fh = null;
            }
            try { if (u.Part != null) File.Delete(u.Part); } catch { }
        }

        void UploadEnd(JsonObject h)
        {
            long fid = J.Long(h, "fid", -1);
            if (!uploads.Remove(fid, out var u)) return;
            bool cancel = J.Bool(h, "cancel", false);
            if (u.Fh != null)
            {
                if (cancel) UploadFail(u, CancelledErr);
                else if (u.Got != u.Size) UploadFail(u, L.T("fayl tam gəlmədi", "file arrived incomplete"));
                else
                {
                    try
                    {
                        u.Fh.Dispose();
                        u.Fh = null;
                        var final = SafePath.Unique(u.Final);
                        File.Move(u.Part, final);
                        batchCount++;
                        return;
                    }
                    catch (Exception ex)
                    {
                        UploadFail(u, ex.Message);
                    }
                }
            }
            if (!cancel) batchErrors.Add($"{u.Rel}: {u.Err}");
        }

        void UploadBatchDone(JsonObject h)
        {
            int count = batchCount;
            var errors = batchErrors;
            batchCount = 0;
            batchErrors = new List<string>();
            var errArr = new JsonArray();
            foreach (var e in errors.Take(20)) errArr.Add((JsonNode)e);
            Ch.Send('Y', new JsonObject
            {
                ["batch"] = h["batch"]?.DeepClone(), ["ok"] = errors.Count == 0, ["count"] = count,
                ["folder"] = inbox, ["errors"] = errArr,
            });
            if (count > 0 || errors.Count > 0) srv.Cb.FilesReceived(inbox, count, errors);
        }

        void AbortUploads()
        {
            foreach (var u in uploads.Values.ToList())
                if (u.Fh != null) UploadFail(u, L.T("bağlantı kəsildi", "connection lost"));
            uploads.Clear();
        }

        // ------------------------------------------------ file list
        static double Epoch(DateTime utc) => (utc - DateTime.UnixEpoch).TotalSeconds;

        void ListDir(JsonObject req)
        {
            string path = J.Str(req, "path", "") ?? "";
            var outp = new JsonObject
            {
                ["req"] = req["req"]?.DeepClone(), ["path"] = path, ["entries"] = new JsonArray(), ["err"] = null, ["parent"] = null,
            };
            try
            {
                if (path == "")
                {
                    outp["entries"] = RootEntries();
                }
                else
                {
                    path = Path.GetFullPath(path);
                    outp["path"] = path;
                    var trimmed = path.TrimEnd('\\', '/');
                    var parent = Path.GetDirectoryName(path.Length <= 3 ? path : trimmed);   // null for a drive root
                    outp["parent"] = string.IsNullOrEmpty(parent) || parent == path ? "" : parent;
                    var list = new List<(bool Dir, string Name, JsonObject O)>();
                    var di = new DirectoryInfo(path);
                    foreach (var fsi in di.EnumerateFileSystemInfos())
                    {
                        if (list.Count >= MaxList) break;
                        try
                        {
                            bool isDir = (fsi.Attributes & FileAttributes.Directory) != 0;
                            long size = isDir ? 0 : ((FileInfo)fsi).Length;
                            list.Add((isDir, fsi.Name, new JsonObject
                            {
                                ["n"] = fsi.Name, ["p"] = fsi.FullName, ["d"] = isDir, ["s"] = size,
                                ["m"] = Epoch(fsi.LastWriteTimeUtc),
                            }));
                        }
                        catch { }
                    }
                    var arr = new JsonArray();
                    foreach (var it in list.OrderBy(x => x.Dir ? 0 : 1).ThenBy(x => x.Name.ToLowerInvariant(), StringComparer.Ordinal))
                        arr.Add((JsonNode)it.O);
                    outp["entries"] = arr;
                }
            }
            catch (Exception ex)
            {
                outp["err"] = ex.Message;
            }
            Ch.Send('l', outp);
        }

        static JsonArray RootEntries()
        {
            var arr = new JsonArray();
            void Add(string label, string p)
            {
                if (!string.IsNullOrEmpty(p) && Directory.Exists(p))
                    arr.Add((JsonNode)new JsonObject { ["n"] = label, ["p"] = p, ["d"] = true, ["s"] = 0, ["m"] = 0 });
            }
            Add(L.T("Masaüstü", "Desktop"), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            Add(L.T("Yükləmələr", "Downloads"), KnownFolders.Downloads());
            Add(L.T("Sənədlər", "Documents"), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            Add(L.T("Şəkillər", "Pictures"), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (Directory.Exists(d.Name))
                        arr.Add((JsonNode)new JsonObject { ["n"] = d.Name, ["p"] = d.Name, ["d"] = true, ["s"] = 0, ["m"] = 0 });
                }
                catch { }
            }
            return arr;
        }

        // ------------------------------------------------ file download (here → client)
        uint NextFid()
        {
            lock (fidLock) return ++fidCounter;
        }

        bool IsCancelled(string rid)
        {
            lock (cancelled) return cancelled.Contains(rid);
        }

        void Download(JsonObject req)
        {
            var ridNode = req["req"]?.DeepClone();
            string rid = ReqId(req);
            int count = 0;
            string err = null;
            try
            {
                var paths = new List<string>();
                if (req["paths"] is JsonArray pa)
                    foreach (var p in pa) { if (p is JsonValue pv && pv.TryGetValue(out string s) && !string.IsNullOrEmpty(s)) paths.Add(s); }
                var items = SafePath.Walk(paths);
                long total = items.Sum(i => i.Size);
                Ch.Send('T', new JsonObject { ["req"] = ridNode?.DeepClone(), ["total"] = total, ["count"] = items.Count });
                var chunk = new byte[AppInfo.Chunk];
                foreach (var (path, rel, size) in items)
                {
                    if (!Alive || IsCancelled(rid))
                    {
                        err = CancelledErr;
                        break;
                    }
                    uint fid = NextFid();
                    Ch.Send('D', new JsonObject { ["req"] = ridNode?.DeepClone(), ["fid"] = fid, ["rel"] = rel, ["size"] = size });
                    bool ok = true;
                    string ferr = null;
                    try
                    {
                        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
                        while (true)
                        {
                            if (IsCancelled(rid))
                            {
                                ok = false;
                                ferr = CancelledErr;
                                break;
                            }
                            int n = f.Read(chunk, 0, chunk.Length);
                            if (n <= 0) break;
                            var msg = new byte[4 + n];
                            BinaryPrimitives.WriteUInt32BigEndian(msg, fid);
                            Buffer.BlockCopy(chunk, 0, msg, 4, n);
                            Ch.Send('d', msg);
                        }
                    }
                    catch (Exception ex) when (!(ex is IOException && Ch.Closed))
                    {
                        if (ex is SocketException || ex is ObjectDisposedException) throw;
                        ok = false;
                        ferr = ex.Message;
                    }
                    Ch.Send('W', new JsonObject { ["req"] = ridNode?.DeepClone(), ["fid"] = fid, ["ok"] = ok, ["err"] = ferr });
                    if (ok) count++;
                }
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }
            try
            {
                Ch.Send('Z', new JsonObject { ["req"] = ridNode?.DeepClone(), ["ok"] = err == null, ["count"] = count, ["err"] = err });
            }
            catch { }
            lock (cancelled) cancelled.Remove(rid);
        }
    }

    static class KnownFolders
    {
        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int SHGetKnownFolderPath(ref Guid rfid, uint flags, IntPtr token, out IntPtr path);

        public static string Downloads()
        {
            var g = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            try
            {
                if (SHGetKnownFolderPath(ref g, 0, IntPtr.Zero, out IntPtr p) == 0 && p != IntPtr.Zero)
                {
                    var s = System.Runtime.InteropServices.Marshal.PtrToStringUni(p);
                    System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p);
                    return s;
                }
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }
}
