// Entry point. Modes:
//   SamirBeam.exe                 — normal window
//   SamirBeam.exe --tray          — start hidden in the tray (used by "Start with Windows")
//   SamirBeam.exe --test-host <port> <password> <inbox> [password|ask|both]
//                                 — headless host for automatic tests (GitHub Actions); runs until killed
//   SamirBeam.exe --service       — Windows service "SamirBeamSvc" (Administrator mode, see Helper.cs)
//   SamirBeam.exe --input-helper  — SYSTEM input helper started by that service (clicks UAC "Yes/No")
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SamirBeam
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            // physical pixels everywhere (capture and SetCursorPos must agree on coordinates)
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            try { Native.timeBeginPeriod(1); } catch { }          // smoother frame pacing (Sleep resolution 1 ms)

            AppDomain.CurrentDomain.UnhandledException += (s, e) => Log.Error("Unhandled: " + e.ExceptionObject);

            if (args.Length > 0 && args[0] == "--test-host")
                return TestHost.Run(args);
            if (args.Length > 0 && args[0] == "--service")          // Windows service (Administrator mode)
                return HelperService.Run();
            if (args.Length > 0 && args[0] == "--input-helper")     // SYSTEM helper started by the service
                return InputHelper.Run();

            var instance = SingleInstance.Claim();
            if (instance == null) return 0;            // already running — it was asked to show itself

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => Log.Error("UI error: " + e.Exception);

            T.InitScale();
            var settings = new Settings();
            L.Lang = settings.Lang;
            Fx.Init(settings);
            Fx.Warm();                                 // render the sound files once (the first sound plays without delay)
            bool startHidden = args.Contains("--tray");
            using var form = new MainForm(settings, instance, startHidden);
            Application.Run(form);
            return 0;
        }
    }

    /// <summary>Only one copy runs (the Python version uses the same port — so the two never run together).</summary>
    static class SingleInstance
    {
        public static Socket Claim()
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                s.ExclusiveAddressUse = true;
                s.Bind(new IPEndPoint(IPAddress.Loopback, AppInfo.InstancePort));
                s.Listen(4);
                return s;
            }
            catch (SocketException)
            {
                s.Dispose();
                try
                {
                    using var c = new TcpClient();
                    c.Connect(IPAddress.Loopback, AppInfo.InstancePort);
                    c.GetStream().Write(Encoding.ASCII.GetBytes("show"));
                }
                catch { }
                return null;
            }
        }

        /// <summary>Calls onShow when another launch asks this copy to show itself.</summary>
        public static void Listen(Socket s, Action onShow)
        {
            new Thread(() =>
            {
                while (true)
                {
                    Socket c;
                    try { c = s.Accept(); }
                    catch { return; }
                    try
                    {
                        c.ReceiveTimeout = 2000;
                        var buf = new byte[16];
                        int n = c.Receive(buf);
                        if (n >= 4 && Encoding.ASCII.GetString(buf, 0, n).StartsWith("show")) onShow();
                    }
                    catch { }
                    finally { c.Dispose(); }
                }
            }) { IsBackground = true, Name = "instance" }.Start();
        }
    }

    /// <summary>Headless host for the automatic compatibility test (no window, auto-approve).</summary>
    static class TestHost
    {
        sealed class Cb : IHostCallbacks
        {
            readonly string logPath;
            public Cb(string logPath) { this.logPath = logPath; }
            void W(string s)
            {
                try { File.AppendAllText(logPath, DateTime.Now.ToString("HH:mm:ss ") + s + Environment.NewLine); } catch { }
            }
            public void SessionStarted(string name, string ip) => W($"session started: {name} {ip}");
            public void SessionEnded(string name) => W($"session ended: {name}");
            public bool AskApproval(string name, string ip, bool canTrust, out bool trust)
            {
                trust = canTrust;                    // the test also checks "Trust this device" in the approval window
                W($"approval asked: {name} {ip} → allow, trust={trust}");
                return true;
            }
            public void TrustedConnected(string name) => W($"trusted device connected: {name}");
            public void Clipboard(string text) => W($"clipboard: {text}");
            public void FilesReceived(string folder, int count, List<string> errors) => W($"files: {count} → {folder}; errors: {errors.Count}");
            public void Log(string msg) => W(msg);
        }

        public static int Run(string[] args)
        {
            if (args.Length < 4) return 2;
            int port = int.Parse(args[1]);
            string password = args[2], inbox = args[3];
            string mode = args.Length > 4 ? args[4] : AppInfo.ModePassword;
            Directory.CreateDirectory(inbox);
            var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
            var baseDir = Path.GetDirectoryName(Path.GetFullPath(inbox)) ?? ".";
            var trustPath = Path.Combine(baseDir, "testhost-trusted.json");
            try { File.Delete(trustPath); } catch { }
            var hs = new HostSettings
            {
                Mode = mode, Salt = salt, Key = Auth.DeriveKey(password, salt),
                Name = "SamirBeam-CS-Test", Inbox = inbox, TlsRequired = false,
                Trust = new TrustStore(trustPath), TrustEnabled = true, TrustSkipAsk = true, TrustDays = 0,
                Hid = Hex.Of(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)),
            };
            var logPath = Path.Combine(baseDir, "testhost.log");
            var host = new HostServer(() => hs, new Cb(logPath), port);
            host.Start();
            File.AppendAllText(logPath, $"listening on {port}, version {AppInfo.Version}{Environment.NewLine}");
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }
    }
}
