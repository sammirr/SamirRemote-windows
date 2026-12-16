// Client side (viewer): connecting to a remote computer or phone, the picture, file transfer, clipboard.
// A port of client_core.py — the same protocol v3 messages, byte for byte. No UI here.
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace SamirBeam
{
    sealed class ConnectError : Exception
    {
        public readonly string Code;
        public ConnectError(string code, string msg) : base(msg) { Code = code; }
    }

    sealed class CancelledException : Exception
    {
        public CancelledException() : base("cancelled") { }
    }

    interface IClientHandlers
    {
        void Frame(int fw, int fh, List<(int X, int Y, byte[] Jpeg)> patches);   // network thread
        void Stats(JsonObject data);
        void Resized(JsonObject info);
        void Clipboard(string text);
        void Listing(JsonObject data);
        void Audio(byte[] pkt);
        void Closed();
    }

    sealed class Transfer
    {
        public readonly string Kind;        // "up" or "down"
        public readonly long Tid;
        public long Total, Done;
        public int Count, OkCount;
        public string Current = "", Folder;
        public readonly List<string> Errors = new List<string>();
        public volatile bool Cancelled, Finished;
        public Action<Transfer> OnProgress, OnDone;
        double last;

        public Transfer(string kind, long tid, Action<Transfer> onProgress, Action<Transfer> onDone)
        {
            Kind = kind;
            Tid = tid;
            OnProgress = onProgress;
            OnDone = onDone;
        }

        public double Percent => Total == 0 ? 100.0 : Math.Min(100.0, Done * 100.0 / Total);

        public void Progress(bool force = false)
        {
            double now = Clock.Now();
            if (OnProgress != null && (force || now - last >= 0.2))
            {
                last = now;
                try { OnProgress(this); } catch { }
            }
        }

        public void Finish()
        {
            lock (this)
            {
                if (Finished) return;
                Finished = true;
            }
            Progress(true);
            try { OnDone?.Invoke(this); } catch { }
        }
    }

    static class Reasons
    {
        // Wire token: hosts send this exact text as the error of a cancelled transfer (don't translate).
        public const string CancelledErr = "ləğv edildi";

        static readonly Dictionary<string, (string, string)> Az = new Dictionary<string, (string, string)>
        {
            ["refused"] = ("Port bağlıdır",
                "Qarşı kompüter cavab verir, amma bu portda heç nə dinləmir.\n\n" +
                "• Qarşıda SamirBeam açıq deyil, və ya\n" +
                "• \"Uzaqdan girişə icazə\" BAĞLI-dır, və ya\n" +
                "• Sol paneldə qırmızı \"Port açıla bilmədi\" yazılıb (SamirBeam-ın başqa nüsxəsi və ya\n" +
                "  başqa proqram (VNC) bu portu tutub — Task Manager-də bağla), və ya\n" +
                "• Port fərqlidir (Ayarlarda port 5900 olmalıdır)."),
            ["timeout"] = ("Cavab yoxdur",
                "Qarşı kompüter heç cavab vermir.\n\n" +
                "• Kompüter sönülü və ya yuxu rejimindədir, ya da interneti kəsilib.\n" +
                "• Qarşıda SamirBeam bağlanıb.\n" +
                "• Ünvan səhvdir və ya kompüterlər fərqli şəbəkədədir.\n" +
                "• Qarşı kompüterdə Windows Firewall SamirBeam-ı bloklayır — orada SamirBeam-ı\n" +
                "  yenidən aç və Firewall soruşanda \"Bəli/Allow\" bas."),
            ["unreachable"] = ("Şəbəkə tapılmır",
                "Bu ünvana yol yoxdur.\n\n" +
                "• BU kompüterin interneti və ya şəbəkəsi yoxdur.\n" +
                "• Ünvan səhv yazılıb."),
            ["old"] = ("Köhnə versiya",
                "Qarşıda SamirBeam-un köhnə versiyası işləyir.\n\n" +
                "• Qarşıda da yeni versiyanı qur.\n" +
                "• Köhnə SamirBeam açıqdırsa (saatın yanındakı ikon), onu bağla."),
            ["other"] = ("Başqa proqram",
                "Bu portda SamirBeam yox, başqa proqram işləyir. Port nömrəsini yoxla."),
        };

        static readonly Dictionary<string, (string, string)> En = new Dictionary<string, (string, string)>
        {
            ["refused"] = ("Port closed",
                "The other computer answers, but nothing is listening on this port.\n\n" +
                "• SamirBeam isn't running there, or\n" +
                "• \"Allow remote access\" is OFF, or\n" +
                "• The left panel shows a red \"Port couldn't be opened\" (another copy of SamirBeam or\n" +
                "  another program (VNC) holds the port — close it in Task Manager), or\n" +
                "• The port is different (it should be 5900 in Settings)."),
            ["timeout"] = ("No reply",
                "The other computer doesn't answer at all.\n\n" +
                "• The computer is off or asleep, or lost its internet.\n" +
                "• SamirBeam was closed there.\n" +
                "• The address is wrong or the computers are on different networks.\n" +
                "• Windows Firewall on the other computer blocks SamirBeam — reopen SamirBeam there\n" +
                "  and click \"Allow\" when the Firewall asks."),
            ["unreachable"] = ("Network not found",
                "There's no route to this address.\n\n" +
                "• THIS computer has no internet or network.\n" +
                "• The address is wrong."),
            ["old"] = ("Old version",
                "An old version of SamirBeam is running there.\n\n" +
                "• Install the new version there too.\n" +
                "• If an old SamirBeam is open (icon next to the clock), close it."),
            ["other"] = ("Another program",
                "Not SamirBeam but another program is running on this port. Check the port number."),
        };

        public static bool Known(string key) => key != null && Az.ContainsKey(key);

        /// <summary>(title, text) of an offline reason in the current language.</summary>
        public static (string Title, string Text) Info(string key)
        {
            var t = L.Lang == "en" ? En : Az;
            return key != null && t.TryGetValue(key, out var v) ? v : t["timeout"];
        }

        /// <summary>Rejection by its code, in THIS computer's language.</summary>
        public static ConnectError Rejected(JsonObject d, bool phone = false)
        {
            string code = J.Str(d, "code", "error") ?? "error";
            string devAz = phone ? "telefon" : "kompüter", devEn = phone ? "phone" : "computer";
            string msg = code switch
            {
                "busy" => L.T($"Qarşı {devAz} hazırda başqa bağlantıdadır.", $"The other {devEn} is busy with another connection."),
                "rejected" => L.T("Qarşı tərəf qoşulmanı rədd etdi.", "The other side declined the connection."),
                "bad_pw" => L.T("Şifrə səhvdir.", "Wrong password."),
                "no_pw" => L.T(phone ? "Qarşı telefonda hələ şifrə təyin edilməyib." : "Qarşı kompüterdə hələ şifrə təyin edilməyib.",
                               $"No password has been set on the other {devEn} yet."),
                "blocked" => L.T("Çox səhv cəhd edildi. Bir neçə dəqiqə sonra yenidən yoxla.", "Too many wrong attempts. Try again in a few minutes."),
                "locked" => L.T("Çox səhv cəhd edildi. 1 dəqiqə sonra yenidən yoxla.", "Too many wrong attempts. Try again in 1 minute."),
                "tls_required" => L.T($"Qarşı {devAz} yalnız şifrəli (TLS) qoşulma qəbul edir. Proqramını yenilə.",
                                      $"The other {devEn} only accepts encrypted (TLS) connections. Update your app."),
                "old_client" => L.T("Sənin SamirBeam-un köhnədir — öz proqramını yenilə.", "Your SamirBeam is outdated — update it."),
                "kicked" => L.T("Qarşı tərəf bağlantını kəsdi.", "The other side ended the connection."),
                "trust_revoked" => L.T("Bu cihaz qarşıda artıq etibarlı deyil — şifrə ilə qoşul.",
                                       "This device is no longer trusted there — connect with the password."),
                _ => null,
            };
            if (msg != null) return new ConnectError(code, msg);
            return new ConnectError(code, J.Str(d, "msg", null) ?? L.T("Qoşulma rədd edildi.", "Connection refused."));
        }

        /// <summary>Reason key from an exception: refused / timeout / unreachable / reset / closed / old / busy / ...</summary>
        public static string ErrorKey(Exception ex)
        {
            if (ex is ConnectError ce)
            {
                var code = ce.Code ?? "";
                if (code == "old_client" || code == "proto") return "old";
                if (code == "bad_pw" || code == "no_pw" || code == "trust_revoked") return "password";
                if (code is "busy" or "rejected" or "blocked" or "tls_required" or "locked") return code;
                return "other";
            }
            if (ex is IOException io && io.InnerException is SocketException ise) ex = ise;
            if (ex is SocketException se)
            {
                switch (se.SocketErrorCode)
                {
                    case SocketError.ConnectionRefused: return "refused";
                    case SocketError.TimedOut: return "timeout";
                    case SocketError.HostNotFound:
                    case SocketError.NoData:
                    case SocketError.TryAgain:
                    case SocketError.NetworkUnreachable:
                    case SocketError.HostUnreachable: return "unreachable";
                    case SocketError.ConnectionReset:
                    case SocketError.ConnectionAborted: return "reset";
                    default: return "timeout";
                }
            }
            if (ex is TimeoutException || ex is OperationCanceledException) return "timeout";
            if (ex is IOException) return "closed";
            if (ex is ProtocolException) return "closed";
            return "other";
        }

        /// <summary>(title, explanation) — reasons for a phone if the remote is a phone, otherwise for a computer.</summary>
        public static (string Title, string Text) Text(string key, bool phone)
        {
            string devEn = phone ? "phone" : "computer";
            string gen = phone ? "Telefonun" : "Qarşı kompüterin", loc = phone ? "Telefonda" : "Qarşı kompüterdə",
                   nom = phone ? "Telefon" : "Qarşı kompüter";
            switch (key)
            {
                case "refused":
                    if (phone)
                        return (L.T("Port bağlıdır", "Port closed"),
                            L.T("• Telefonda SamirBeam bağlanıb və ya «Uzaqdan girişə icazə ver» söndürülüb.\n" +
                                "• Telefon kilidlənib və ekran paylaşımı dayanıb — telefonu açıb paylaşımı yenidən başlat.",
                                "• SamirBeam was closed on the phone or «Allow remote access» was turned off.\n" +
                                "• The phone was locked and screen sharing stopped — unlock it and start sharing again."));
                    return (L.T("Port bağlıdır", "Port closed"),
                        L.T("• Qarşı kompüterdə SamirBeam bağlanıb və ya «Uzaqdan girişə icazə» söndürülüb.\n" +
                            "• Port fərqlidir (5900 olmalıdır).",
                            "• SamirBeam was closed on the other computer or «Allow remote access» is off.\n" +
                            "• The port is different (should be 5900)."));
                case "timeout":
                    if (phone)
                        return (L.T("Cavab yoxdur", "No reply"),
                            L.T("• Telefon sönüb, yuxuya gedib və ya interneti kəsilib.\n" +
                                "• Ünvan səhvdir və ya telefon başqa şəbəkədədir.\n" +
                                "• Telefonun interneti dəyişdi (Wi-Fi ↔ mobil) — bir neçə saniyə gözlə.",
                                "• The phone is off, asleep, or lost its internet.\n" +
                                "• The address is wrong or the phone is on another network.\n" +
                                "• The phone switched networks (Wi-Fi ↔ mobile) — wait a few seconds."));
                    return (L.T("Cavab yoxdur", "No reply"),
                        L.T("• Qarşı kompüter sönüb, yuxuya gedib və ya interneti kəsilib.\n" +
                            "• Ünvan səhvdir və ya kompüter başqa şəbəkədədir.",
                            "• The other computer is off, asleep, or lost its internet.\n" +
                            "• The address is wrong or the computer is on another network."));
                case "unreachable":
                    return (L.T("Şəbəkə tapılmır", "Network not found"),
                        L.T("• Ünvan səhv yazılıb.\n" +
                            "• Bu kompüterin interneti yoxdur.",
                            "• The address is wrong.\n" +
                            "• This computer has no internet."));
                case "reset":
                    return (L.T("Bağlantı qəfil qırıldı", "Connection reset"),
                        L.T($"• {gen} interneti dəyişdi və ya bir anlıq kəsildi.\n• {loc} SamirBeam yenidən başladı.",
                            $"• The {devEn}'s network changed or dropped for a moment.\n• SamirBeam restarted on the {devEn}."));
                case "closed":
                    if (phone)
                        return (L.T("Telefon bağlantını bağladı", "The phone closed the connection"),
                            L.T("• Telefon kilidləndi və ekran paylaşımı dayandı — telefonu aç, paylaşımı yenidən başlat.\n" +
                                "• Telefonda SamirBeam bağlandı və ya paylaşım dayandırıldı.",
                                "• The phone was locked and screen sharing stopped — unlock it and start sharing again.\n" +
                                "• SamirBeam was closed or sharing was stopped on the phone."));
                    return (L.T("Qarşı tərəf bağlantını bağladı", "The other side closed the connection"),
                        L.T($"• {loc} SamirBeam bağlandı və ya paylaşım dayandırıldı.",
                            $"• SamirBeam was closed or sharing was stopped on the {devEn}."));
                case "dead":
                    return (L.T("Cavab gəlmədi (bağlantı dondu)", "No reply (connection froze)"),
                        L.T($"• {gen} interneti zəifləyib və ya kəsilib.\n• {nom} yuxuya gedib.",
                            $"• The {devEn}'s internet got weak or dropped.\n• The {devEn} went to sleep."));
                case "busy":
                    return (L.T("Məşğuldur", "Busy"), L.T("• Qarşı tərəf hazırda başqa bağlantıdadır.", "• The other side is in another session."));
                case "rejected":
                    return (L.T("Rədd edildi", "Declined"), L.T("• Qarşı tərəf qoşulmanı rədd etdi.", "• The other side declined the connection."));
                case "password":
                    return (L.T("Şifrə lazımdır", "Password needed"),
                        L.T("• Saxlanmış şifrə yoxdur və ya dəyişib — pəncərəni bağlayıb yenidən qoşul və şifrəni yaz.",
                            "• No saved password or it changed — close this window, reconnect and enter the password."));
                case "old":
                    return (L.T("Köhnə versiya", "Old version"), L.T("• Qarşı tərəfdə SamirBeam-u yenilə.", "• Update SamirBeam on the other side."));
                case "blocked":
                case "tls_required":
                case "locked":
                    return (L.T("Qəbul edilmədi", "Not accepted"),
                        L.T("• Qarşı tərəf bu qoşulmanı indi qəbul etmir.", "• The other side doesn't accept this connection now."));
            }
            return (L.T("Bağlantı kəsildi", "Disconnected"), "");
        }
    }

    static class ClientNet
    {
        /// <summary>TCP connect with a timeout (seconds).</summary>
        public static Socket Connect(string host, int port, double timeout)
        {
            var addrs = Dns.GetHostAddresses(host);
            var addr = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.FirstOrDefault();
            if (addr == null) throw new SocketException((int)SocketError.HostNotFound);
            var s = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeout));
                try
                {
                    s.ConnectAsync(new IPEndPoint(addr, port), cts.Token).AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    throw new SocketException((int)SocketError.TimedOut);
                }
                s.NoDelay = true;
                SetKeepAlive(s);
                return s;
            }
            catch
            {
                s.Dispose();
                throw;
            }
        }

        /// <summary>Detect a dead connection within ~20 s (the Windows default was 2 hours).</summary>
        static void SetKeepAlive(Socket s)
        {
            try
            {
                s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
                s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
                s.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 4);
            }
            catch { }
        }

        /// <summary>TCP + (optional) TLS. Falls back to plain text if TLS fails twice (like the Python viewer).</summary>
        public static BeamChannel Open(string host, int port, double timeout, bool useTls, int maxMsg)
        {
            var s = Connect(host, port, timeout);
            if (useTls)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        var ssl = Tls.WrapClient(s, timeout);
                        return new BeamChannel(s, ssl, maxMsg, true);
                    }
                    catch
                    {
                        try { s.Dispose(); } catch { }
                        s = Connect(host, port, timeout);
                    }
                }
            }
            return new BeamChannel(s, new NetworkStream(s, ownsSocket: false), maxMsg, false);
        }

        /// <summary>(state, reason, info): state "online"/"busy"/"offline"; reason is a Reasons key.</summary>
        public static (string State, string Reason, JsonObject Info) Probe(string host, int port, double timeout = 2.5)
        {
            BeamChannel ch;
            try
            {
                ch = Open(host, port, timeout, true, 65536);
            }
            catch (Exception ex)
            {
                var k = Reasons.ErrorKey(ex);
                if (k == "refused" || k == "unreachable") return ("offline", k, null);
                return ("offline", "timeout", null);
            }
            try
            {
                ch.SetReadTimeout((int)(timeout * 1000));
                (char kind, byte[] data) m;
                try { m = ch.Recv(); }
                catch { return ("offline", "other", null); }
                if (m.kind != 'N') return ("offline", "other", null);
                var hello = J.Parse(m.data);
                if (J.Long(hello, "v", 1) < AppInfo.ProtoVersion) return ("offline", "old", null);
                ch.Send('P');
                m = ch.Recv();
                if (m.kind != 'p') return ("offline", "other", null);
                var info = J.Parse(m.data);
                return (J.Bool(info, "busy") ? "busy" : "online", null, info);
            }
            catch
            {
                return ("offline", "other", null);
            }
            finally
            {
                ch.Close();
            }
        }

        public static bool PortOpen(string host, int port, double timeout = 2.0)
        {
            try
            {
                using var s = Connect(host, port, timeout);
                return true;
            }
            catch { return false; }
        }

        /// <summary>Does this device have internet? Short TCP connects to public DNS servers.</summary>
        public static bool InternetOk(double timeout = 1.5)
        {
            foreach (var (h, p) in new[] { ("1.1.1.1", 443), ("8.8.8.8", 443), ("1.1.1.1", 53), ("9.9.9.9", 53) })
            {
                try
                {
                    using var s = Connect(h, p, timeout);
                    return true;
                }
                catch { }
            }
            return false;
        }
    }

    sealed class ClientSession
    {
        public const double DeadAfter = 12.0;
        const double StallAfter = 3.0, NudgeEvery = 8.0, ReconnectAfterNudge = 6.0;
        const long RxFlowBytes = 24 * 1024;
        const int ClientMaxMsg = 64 * 1024 * 1024;

        public readonly string Host;
        public readonly int Port;
        readonly bool useTls;
        public bool Tls;
        public IClientHandlers H;
        BeamChannel ch;
        public JsonObject Hello = new JsonObject(), Info = new JsonObject();
        volatile bool alive;
        public bool Alive => alive;
        long ids;
        readonly Dictionary<long, Transfer> downloads = new Dictionary<long, Transfer>();
        readonly Dictionary<long, DlFile> downFiles = new Dictionary<long, DlFile>();
        readonly Dictionary<long, (Transfer Tr, ManualResetEventSlim Ev)> uploads = new Dictionary<long, (Transfer, ManualResetEventSlim)>();
        readonly object uploadLock = new object();
        long rxBytes;
        public long RxBytes => Interlocked.Read(ref rxBytes);
        public string LastPw;                      // memory only: for automatic reconnect
        // trusted devices (Trust.cs)
        public bool TrustFirst;                    // this device was trusted there: try without a password first
        public bool TrustRequest;                  // "remember this device" ticked in the password window
        public bool Trusted => J.Bool(Info, "trusted");      // the host trusts this device now
        public string Kicked;                      // the remote ended the session on purpose (X)
        public Exception EndError;
        public volatile string StallReason;       // "dead" / "stalled"
        // stall detector
        public string CurPreset = "auto";
        public int[] CurView;
        double lastFrame, lastInput, lastNudge;
        public double? LastHostFps;
        public long LastCapErr;
        readonly List<(double T, long Bytes)> rxHist = new List<(double, long)>();
        int nudges, badMsgs;
        long rxTotal;

        sealed class DlFile
        {
            public Transfer Tr;
            public string Rel, Final, Part;
            public long Size, Got;
            public FileStream Fh;
        }

        public ClientSession(string host, int port, IClientHandlers handlers, bool useTls = true)
        {
            Host = host;
            Port = port;
            H = handlers;
            this.useTls = useTls;
        }

        long NextId() => Interlocked.Increment(ref ids);

        public bool IsPhone => J.Bool(Info, "phone") || J.Bool(Hello, "phone");

        // ------------------------------------------------ connect
        /// <summary>getPassword(hello) → password or null (cancel). Returns the screen info on success.</summary>
        public JsonObject Open(Func<JsonObject, string> getPassword, string clientName, Action onWaiting = null, double timeout = 10)
        {
            var c = ClientNet.Open(Host, Port, timeout, useTls, ClientMaxMsg);
            Tls = c.IsTls;
            try
            {
                c.SetReadTimeout((int)(timeout * 1000));
                var (kind, data) = c.Recv();
                if (kind == 'X') throw Reasons.Rejected(J.Parse(data));
                if (kind != 'N') throw new ConnectError("proto", L.T("Bu SamirBeam serveri deyil.", "This is not a SamirBeam server."));
                Hello = J.Parse(data);
                if (J.Long(Hello, "v", 1) < AppInfo.ProtoVersion)
                    throw new ConnectError("proto", L.T("Qarşı tərəfdə köhnə versiya var. Onu da yenilə.", "The other side has an old version. Update it too."));
                string mac = "";
                bool hostTrust = J.Bool(Hello, "trust") && !string.IsNullOrEmpty(J.Str(Hello, "hid", null));
                bool trustOnly = hostTrust && TrustFirst;          // trusted there → no password window
                if (J.Bool(Hello, "need_pw") && !trustOnly)
                {
                    c.SetReadTimeout(0);
                    var pw = getPassword(Hello);
                    if (pw == null) throw new CancelledException();
                    LastPw = pw;
                    var key = Auth.DeriveKey(pw, Hex.Parse(J.Str(Hello, "salt", "")) ?? Array.Empty<byte>());
                    mac = Auth.Mac(key, Hex.Parse(J.Str(Hello, "nonce", "")) ?? Array.Empty<byte>());
                }
                c.SetReadTimeout((int)(timeout * 1000));
                var auth = new JsonObject
                {
                    ["mac"] = mac, ["name"] = clientName, ["v"] = AppInfo.ProtoVersion,
                    ["dec"] = new JsonArray((JsonNode)"jpeg"),
                };
                if (hostTrust)
                {
                    try
                    {
                        auth["dpub"] = Hex.Of(DeviceIdentity.Public);
                        auth["dsig"] = Hex.Of(DeviceIdentity.Sign(TrustProto.Message(J.Str(Hello, "nonce", ""), J.Str(Hello, "hid", ""))));
                        auth["dkind"] = "pc";
                        if (TrustRequest) auth["trust_req"] = true;
                    }
                    catch (Exception ex)
                    {
                        Log.Error("device key: " + ex.Message);          // no key → just the password
                        if (trustOnly) throw new ConnectError("trust_revoked", L.T("Cihaz açarı oxunmadı — şifrə ilə qoşul.", "The device key couldn't be read — connect with the password."));
                    }
                }
                c.Send('A', auth);
                (kind, data) = c.Recv();
                if (kind == 'Q')
                {
                    onWaiting?.Invoke();
                    c.SetReadTimeout(75000);
                    (kind, data) = c.Recv();
                }
                if (kind == 'X') throw Reasons.Rejected(J.Parse(data), J.Bool(Hello, "phone"));
                if (kind != 'H') throw new ConnectError("proto", L.T("Gözlənilməz cavab.", "Unexpected reply."));
                Info = J.Parse(data);
                c.SetReadTimeout(0);
            }
            catch
            {
                c.Close();
                throw;
            }
            ch = c;
            alive = true;
            lastFrame = Clock.Now();
            new Thread(RecvLoop) { IsBackground = true, Name = "client-recv" }.Start();
            new Thread(Watchdog) { IsBackground = true, Name = "client-watchdog" }.Start();
            return Info;
        }

        // ------------------------------------------------ stall detector
        public double SinceRx => ch?.Idle ?? 0.0;

        void Watchdog()
        {
            int tick = 0;
            while (alive)
            {
                Thread.Sleep(1000);
                if (!alive) return;
                tick++;
                if (tick % 3 == 0) Send('E', new JsonObject { ["t"] = "ping" });
                try
                {
                    if (SinceRx > DeadAfter)
                    {
                        GiveUp("dead", $"nothing received for {DeadAfter:0} s — connection is dead");
                        return;
                    }
                    CheckStall();
                }
                catch (Exception ex)
                {
                    Log.Error("watchdog: " + ex.Message);
                }
            }
        }

        bool RxFlowing()
        {
            double now = Clock.Now();
            long tot = Interlocked.Read(ref rxTotal);
            rxHist.Add((now, tot));
            while (rxHist.Count > 0 && now - rxHist[0].T > StallAfter) rxHist.RemoveAt(0);
            return rxHist.Count > 1 && tot - rxHist[0].Bytes > RxFlowBytes;
        }

        void CheckStall()
        {
            double now = Clock.Now();
            bool flowing = RxFlowing();
            double li = lastInput, lf = lastFrame;
            if (li <= lf || now - li < StallAfter || now - lf < StallAfter) return;
            if (now - li > 60) return;
            if (flowing) return;
            if (LastCapErr != 0) return;
            if (lastNudge > li && now - lastNudge >= ReconnectAfterNudge)
            {
                if (IsPhone && (LastHostFps == null || LastHostFps == 0))
                {
                    GiveUp("stalled", "still no frame after a nudge — reconnecting");
                    return;
                }
                if (now - lastNudge < NudgeEvery) return;
            }
            if (now - lastNudge < NudgeEvery) return;
            Nudge();
        }

        void Nudge()
        {
            lastNudge = Clock.Now();
            nudges++;
            string cur = string.IsNullOrEmpty(CurPreset) ? "auto" : CurPreset;
            string alt = cur == "low" ? "medium" : "low";
            if (!IsPhone)
            {
                Send('E', new JsonObject { ["t"] = "cfg", ["preset"] = cur });
                return;
            }
            Log.Error($"Stream stalled ({Host}) — nudge #{nudges} ({cur}→{alt}→{cur})");
            if (!Send('E', new JsonObject { ["t"] = "cfg", ["preset"] = alt })) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(800);
                if (alive) Send('E', new JsonObject { ["t"] = "cfg", ["preset"] = cur });
            });
        }

        void GiveUp(string reason, string text)
        {
            StallReason = reason;
            Log.Error($"{Host}: {text}");
            try { ch?.Close(); } catch { }
        }

        public void Close()
        {
            alive = false;
            try { ch?.Close(); } catch { }
        }

        public bool Send(char kind, JsonNode payload)
        {
            if (!alive) return false;
            try
            {
                ch.Send(kind, payload);
                return true;
            }
            catch
            {
                alive = false;
                return false;
            }
        }

        public bool Send(char kind, byte[] payload)
        {
            if (!alive) return false;
            try
            {
                ch.Send(kind, payload);
                return true;
            }
            catch
            {
                alive = false;
                return false;
            }
        }

        public bool Send(char kind, string text) => Send(kind, Encoding.UTF8.GetBytes(text ?? ""));

        static readonly HashSet<string> InputEvents = new HashSet<string> { "down", "up", "kd", "ku", "scroll", "phone" };

        public bool Event(JsonObject ev)
        {
            var t = J.Str(ev, "t", "");
            if (t == "cfg")
            {
                if (ev.ContainsKey("preset")) CurPreset = J.Str(ev, "preset", "auto");
                if (ev["view"] is JsonArray va && va.Count == 2 && J.IsInt(va[0], out long vw) && J.IsInt(va[1], out long vh))
                    CurView = new[] { (int)vw, (int)vh };
            }
            else if (InputEvents.Contains(t) && lastInput <= lastFrame)
                lastInput = Clock.Now();
            return Send('E', ev);
        }

        public bool SendClipboard(string text) => Send('C', text);

        public long RequestList(string path)
        {
            long rid = NextId();
            Send('L', new JsonObject { ["req"] = rid, ["path"] = path ?? "" });
            return rid;
        }

        // ------------------------------------------------ receive loop
        void RecvLoop()
        {
            try
            {
                while (true)
                {
                    var (kind, data) = ch.Recv();
                    Interlocked.Add(ref rxTotal, data.Length + 5);
                    try
                    {
                        switch (kind)
                        {
                            case 'F':
                                OnFrame(data);
                                break;
                            case 'S':
                            {
                                var st = J.Parse(data);
                                if (st.ContainsKey("fps")) LastHostFps = J.Dbl(st, "fps");
                                LastCapErr = J.Long(st, "cap_err", 0);
                                H.Stats(st);
                                break;
                            }
                            case 'd':
                                if (data.Length >= 4)
                                {
                                    long fid = BinaryPrimitives.ReadUInt32BigEndian(data);
                                    DlChunk(fid, data, 4);
                                }
                                break;
                            case 'R':
                            {
                                var d = J.Parse(data);
                                if (J.Bool(d, "codec_fail")) break;           // only JPEG is requested here
                                foreach (var kv in d.ToList()) Info[kv.Key] = kv.Value?.DeepClone();
                                H.Resized(Info);
                                break;
                            }
                            case 'C':
                                H.Clipboard(Encoding.UTF8.GetString(data));
                                break;
                            case 'O':
                                H.Audio(data);
                                break;
                            case 'l':
                                H.Listing(J.Parse(data));
                                break;
                            case 'T':
                            {
                                var d = J.Parse(data);
                                Transfer tr;
                                lock (downloads) downloads.TryGetValue(J.Long(d, "req", -1), out tr);
                                if (tr != null)
                                {
                                    tr.Total = J.Long(d, "total", 0);
                                    tr.Count = (int)J.Long(d, "count", 0);
                                    tr.Progress(true);
                                }
                                break;
                            }
                            case 'D':
                                DlBegin(J.Parse(data));
                                break;
                            case 'W':
                                DlEnd(J.Parse(data));
                                break;
                            case 'Z':
                                DlDone(J.Parse(data));
                                break;
                            case 'X':
                            {
                                var d = J.Parse(data);
                                Kicked = J.Str(d, "msg", null) ?? L.T("Qarşı tərəf bağlantını kəsdi.", "The other side ended the connection.");
                                throw new EndOfStreamException("kicked");
                            }
                            case 'Y':
                            {
                                var d = J.Parse(data);
                                (Transfer Tr, ManualResetEventSlim Ev) item;
                                bool found;
                                lock (uploads) found = uploads.TryGetValue(J.Long(d, "batch", -1), out item);
                                if (found)
                                {
                                    item.Tr.OkCount = (int)J.Long(d, "count", 0);
                                    item.Tr.Folder = J.Str(d, "folder", null);
                                    if (d["errors"] is JsonArray errs)
                                        foreach (var e in errs) item.Tr.Errors.Add(e?.ToString() ?? "");
                                    item.Ev.Set();
                                }
                                break;
                            }
                        }
                    }
                    catch (EndOfStreamException) { throw; }
                    catch (ProtocolException) { throw; }
                    catch (Exception hex)
                    {
                        badMsgs++;
                        if (badMsgs <= 5) Log.Error($"{Host}: message error ({kind}): {hex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                if (Kicked == null) EndError = ex;
                if (alive)
                    Log.Error($"Client connection ended ({Host}): {ex.Message}, reason={StallReason}, {SinceRx:0.0} s since the last message");
            }
            alive = false;
            try { ch.Close(); } catch { }
            List<DlFile> files;
            lock (downloads)
            {
                files = downFiles.Values.ToList();
                downFiles.Clear();
            }
            foreach (var fd in files) DlDiscard(fd);
            List<Transfer> trs;
            lock (downloads) trs = downloads.Values.ToList();
            foreach (var tr in trs)
            {
                if (!tr.Finished)
                {
                    tr.Errors.Add(L.T("bağlantı kəsildi", "connection lost"));
                    tr.Finish();
                }
            }
            lock (uploads)
                foreach (var u in uploads.Values) u.Ev.Set();
            try { H.Closed(); } catch (Exception ex) { Log.Error("closed handler: " + ex.Message); }
        }

        void OnFrame(byte[] data)
        {
            if (data.Length < 10) throw new ProtocolException("short frame");
            uint seq = BinaryPrimitives.ReadUInt32BigEndian(data);
            int fw = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
            int fh = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
            int n = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(8));
            int off = 10;
            var patches = new List<(int, int, byte[])>(n);
            for (int i = 0; i < n; i++)
            {
                if (off + 8 > data.Length) throw new ProtocolException("bad frame");
                int x = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(off));
                int y = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(off + 2));
                int len = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(off + 4));
                off += 8;
                if (len < 0 || off + len > data.Length) throw new ProtocolException("bad frame");
                var jpg = new byte[len];
                Buffer.BlockCopy(data, off, jpg, 0, len);
                off += len;
                patches.Add((x, y, jpg));
            }
            Interlocked.Add(ref rxBytes, data.Length);
            lastFrame = Clock.Now();
            try
            {
                H.Frame(fw, fh, patches);
            }
            finally
            {
                var ack = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(ack, seq);
                Send('a', ack);                    // you may send the next frame
            }
        }

        // ------------------------------------------------ download (remote → here)
        public Transfer Download(IEnumerable<string> paths, string destDir, Action<Transfer> onProgress, Action<Transfer> onDone)
        {
            long rid = NextId();
            var tr = new Transfer("down", rid, onProgress, onDone) { Folder = destDir };
            lock (downloads) downloads[rid] = tr;
            var arr = new JsonArray();
            foreach (var p in paths) arr.Add((JsonNode)p);
            if (!Send('G', new JsonObject { ["req"] = rid, ["paths"] = arr }))
            {
                tr.Errors.Add(L.T("bağlantı yoxdur", "not connected"));
                tr.Finish();
            }
            return tr;
        }

        public void Cancel(Transfer tr)
        {
            tr.Cancelled = true;
            if (tr.Kind == "down") Send('K', new JsonObject { ["req"] = tr.Tid });
        }

        void DlBegin(JsonObject d)
        {
            Transfer tr;
            lock (downloads) downloads.TryGetValue(J.Long(d, "req", -1), out tr);
            if (tr == null) return;
            var fd = new DlFile { Tr = tr, Rel = J.Str(d, "rel", ""), Size = J.Long(d, "size", 0) };
            try
            {
                Directory.CreateDirectory(tr.Folder);
                fd.Final = SafeJoinNoCreate(tr.Folder, fd.Rel);
                Directory.CreateDirectory(Path.GetDirectoryName(fd.Final));
                fd.Part = SafePath.Unique(fd.Final + ".part");
                fd.Fh = new FileStream(fd.Part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
            }
            catch (Exception ex)
            {
                lock (tr.Errors) tr.Errors.Add($"{fd.Rel}: {ex.Message}");
            }
            tr.Current = fd.Rel;
            lock (downloads) downFiles[J.Long(d, "fid", -1)] = fd;
        }

        /// <summary>The target path inside base (not made unique yet — that happens on rename).</summary>
        static string SafeJoinNoCreate(string baseDir, string rel)
        {
            var parts = SafePath.RelParts(rel);
            var baseAbs = Path.GetFullPath(baseDir).TrimEnd('\\', '/');
            var target = Path.GetFullPath(Path.Combine(new[] { baseAbs }.Concat(parts).ToArray()));
            if (!target.StartsWith(baseAbs + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(L.T("qovluqdan kənara çıxmaq qadağandır", "leaving the folder is not allowed"));
            return target;
        }

        void DlChunk(long fid, byte[] data, int off)
        {
            DlFile fd;
            lock (downloads) downFiles.TryGetValue(fid, out fd);
            if (fd == null) return;
            int n = data.Length - off;
            Interlocked.Add(ref rxBytes, n);
            fd.Tr.Done += n;
            if (fd.Fh != null)
            {
                try
                {
                    fd.Fh.Write(data, off, n);
                    fd.Got += n;
                }
                catch (Exception ex)
                {
                    lock (fd.Tr.Errors) fd.Tr.Errors.Add($"{fd.Rel}: {ex.Message}");
                    DlDiscard(fd);
                }
            }
            fd.Tr.Progress();
        }

        static void DlDiscard(DlFile fd)
        {
            if (fd.Fh == null) return;
            try { fd.Fh.Dispose(); } catch { }
            fd.Fh = null;
            try { File.Delete(fd.Part); } catch { }
        }

        void DlEnd(JsonObject d)
        {
            DlFile fd;
            long fid = J.Long(d, "fid", -1);
            lock (downloads)
            {
                downFiles.TryGetValue(fid, out fd);
                downFiles.Remove(fid);
            }
            if (fd == null || fd.Fh == null) return;
            var tr = fd.Tr;
            if (J.Bool(d, "ok") && fd.Got == fd.Size)
            {
                try
                {
                    fd.Fh.Dispose();
                    fd.Fh = null;
                    File.Move(fd.Part, SafePath.Unique(fd.Final));
                    tr.OkCount++;
                    return;
                }
                catch (Exception ex)
                {
                    lock (tr.Errors) tr.Errors.Add($"{fd.Rel}: {ex.Message}");
                }
            }
            else
            {
                var err = J.Str(d, "err", null);
                if (!string.IsNullOrEmpty(err) && err != Reasons.CancelledErr)
                    lock (tr.Errors) tr.Errors.Add($"{fd.Rel}: {err}");
            }
            DlDiscard(fd);
        }

        void DlDone(JsonObject d)
        {
            Transfer tr;
            long rid = J.Long(d, "req", -1);
            lock (downloads)
            {
                downloads.TryGetValue(rid, out tr);
                downloads.Remove(rid);
            }
            if (tr == null) return;
            var err = J.Str(d, "err", null);
            if (!string.IsNullOrEmpty(err) && err != Reasons.CancelledErr)
                lock (tr.Errors) tr.Errors.Add(err);
            tr.Finish();
        }

        // ------------------------------------------------ upload (here → remote)
        public Transfer Upload(List<string> paths, Action<Transfer> onProgress, Action<Transfer> onDone)
        {
            var tr = new Transfer("up", NextId(), onProgress, onDone);
            new Thread(() => UploadWorker(tr, paths)) { IsBackground = true, Name = "client-upload" }.Start();
            return tr;
        }

        void UploadWorker(Transfer tr, List<string> paths)
        {
            lock (uploadLock)
            {
                var ev = new ManualResetEventSlim(false);
                lock (uploads) uploads[tr.Tid] = (tr, ev);
                try
                {
                    var items = SafePath.Walk(paths);
                    tr.Total = items.Sum(i => i.Size);
                    tr.Count = items.Count;
                    tr.Progress(true);
                    var buf = new byte[AppInfo.Chunk + 4];
                    foreach (var (path, rel, size) in items)
                    {
                        if (tr.Cancelled || !alive) break;
                        long fid = NextId();
                        tr.Current = rel;
                        ch.Send('U', new JsonObject { ["fid"] = fid, ["rel"] = rel, ["size"] = size });
                        long sent = 0;
                        bool cancel = false;
                        try
                        {
                            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
                            BinaryPrimitives.WriteUInt32BigEndian(buf, (uint)fid);
                            while (sent < size)
                            {
                                if (tr.Cancelled)
                                {
                                    cancel = true;
                                    break;
                                }
                                int want = (int)Math.Min(AppInfo.Chunk, size - sent);
                                int got = f.Read(buf, 4, want);
                                if (got <= 0) break;
                                var msg = new byte[4 + got];
                                Buffer.BlockCopy(buf, 0, msg, 0, 4 + got);
                                ch.Send('u', msg);
                                sent += got;
                                tr.Done += got;
                                tr.Progress();
                            }
                        }
                        catch (IOException ex) when (!(ex.InnerException is SocketException))
                        {
                            lock (tr.Errors) tr.Errors.Add($"{rel}: {ex.Message}");
                            cancel = true;
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            lock (tr.Errors) tr.Errors.Add($"{rel}: {ex.Message}");
                            cancel = true;
                        }
                        ch.Send('V', new JsonObject { ["fid"] = fid, ["cancel"] = cancel });
                    }
                    if (alive)
                    {
                        ch.Send('B', new JsonObject { ["batch"] = tr.Tid });
                        if (!ev.Wait(TimeSpan.FromSeconds(120)))
                            lock (tr.Errors) tr.Errors.Add(L.T("qarşı tərəf cavab vermədi", "the other side did not answer"));
                    }
                    else
                        lock (tr.Errors) tr.Errors.Add(L.T("bağlantı kəsildi", "connection lost"));
                }
                catch (Exception ex)
                {
                    lock (tr.Errors) tr.Errors.Add(ex.Message);
                }
                finally
                {
                    lock (uploads) uploads.Remove(tr.Tid);
                    tr.Finish();
                }
            }
        }
    }
}
