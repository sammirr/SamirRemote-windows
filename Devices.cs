// The saved computer/phone list (devices.json — the same file as the Python version), small helpers,
// Windows features (Administrator mode, UAC, firewall, shortcuts) and the phone tools (adb / scrcpy).
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SamirBeam
{
    static class Fmt
    {
        public static string Size(long n)
        {
            double v = n;
            foreach (var unit in new[] { "B", "KB", "MB", "GB" })
            {
                if (v < 1024 || unit == "GB")
                    return unit == "B" ? $"{v:0} {unit}" : $"{v:0.0} {unit}";
                v /= 1024;
            }
            return $"{v:0.0} TB";
        }

        public static double UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        public static string Ago(double ts)
        {
            if (ts <= 0) return L.T("heç vaxt", "never");
            double d = UnixNow() - ts;
            if (d < 60) return L.T("indicə", "just now");
            if (d < 3600) return L.T($"{(int)(d / 60)} dəq əvvəl", $"{(int)(d / 60)} min ago");
            if (d < 86400) return L.T($"{(int)(d / 3600)} saat əvvəl", $"{(int)(d / 3600)} h ago");
            if (d < 86400 * 30) return L.T($"{(int)(d / 86400)} gün əvvəl", $"{(int)(d / 86400)} days ago");
            return DateTimeOffset.FromUnixTimeMilliseconds((long)(ts * 1000)).LocalDateTime.ToString("dd.MM.yyyy");
        }

        /// <summary>"192.168.1.20" or "192.168.1.20:5901" → (host, port). Throws FormatException.</summary>
        public static (string Host, int Port) ParseAddress(string text, int defPort = AppInfo.DefaultPort)
        {
            text = (text ?? "").Trim();
            int port = defPort;
            if (text.Count(c => c == ':') == 1)
            {
                int i = text.LastIndexOf(':');
                if (!int.TryParse(text.Substring(i + 1), out port) || port <= 0 || port >= 65536)
                    throw new FormatException(L.T("port səhvdir", "invalid port"));
                text = text.Substring(0, i);
            }
            if (text.Length == 0) throw new FormatException(L.T("ünvan boşdur", "address is empty"));
            return (text, port);
        }

        static readonly Regex PhoneName = new Regex(
            @"(phone|telefon|galaxy|iphone|ipad|redmi|xiaomi|poco|vivo|oppo|realme|huawei|honor|pixel|oneplus|" +
            @"samsung|nokia|motorola|moto |infinix|tecno|\bitel\b|\bzte\b|nothing phone|sm-[a-z]\d|\bv2\d{3}|" +
            @"\b[asmz]\d{2}\b|\bnote ?\d+|\bultra\b|\bpro max\b|\bfold|\bflip)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Does a device name look like a phone? (same rule as the APK and the Python version)</summary>
        public static bool LooksLikePhone(string name)
        {
            var n = (name ?? "").ToLowerInvariant();
            if (n.Length == 0 || n.StartsWith("desktop-") || n.StartsWith("laptop-") || n.Contains("kompüter") || n.Contains("computer"))
                return false;
            return PhoneName.IsMatch(n);
        }

        public static string ModeText(string key) => key switch
        {
            AppInfo.ModeAsk => L.T("Təsdiq ilə (şifrəsiz, \"İcazə ver\" basılmalıdır)", "With approval (no password, \"Allow\" must be pressed)"),
            AppInfo.ModeBoth => L.T("Şifrə + təsdiq", "Password + approval"),
            _ => L.T("Şifrə ilə (avtomatik qəbul)", "With password (accepted automatically)"),
        };

        public static readonly string[] Modes = { AppInfo.ModePassword, AppInfo.ModeAsk, AppInfo.ModeBoth };
    }

    /// <summary>One saved device. Unknown keys from other versions are kept as they are.</summary>
    sealed class Device
    {
        public JsonObject O;
        public Device(JsonObject o) { O = o; }
        public string Id => J.Str(O, "id", "");
        public string Type => J.Str(O, "type", "pc");
        public string Name => J.Str(O, "name", Host);
        public string Host => J.Str(O, "host", "");
        public int Port => (int)J.Long(O, "port", Type == "pc" ? AppInfo.DefaultPort : 5555);
        public double Last => J.Dbl(O, "last", 0);
        public string Pw => J.Str(O, "pw", null);
        public bool Audio => J.Bool(O, "audio");
        public string Os => J.Str(O, "os", null);
        public bool Trusted => J.Bool(O, "trusted");      // that computer/phone trusts THIS device (no password)

        /// <summary>Learned type (os) first, otherwise a guess from the name.</summary>
        public bool IsPhone
        {
            get
            {
                if (Type == "phone" || Os == "android") return true;
                if (Os == "windows") return false;
                return Fmt.LooksLikePhone(Name);
            }
        }

        public Device Copy() => new Device((JsonObject)O.DeepClone());
    }

    sealed class DeviceStore
    {
        public static readonly string FilePath = Path.Combine(AppInfo.AppDir, "devices.json");
        static readonly string OldPath = Path.Combine(AppInfo.AppDir, "computers.json");
        readonly object lk = new object();
        List<JsonObject> items = new List<JsonObject>();

        public DeviceStore()
        {
            JsonArray arr = Read(FilePath) ?? Read(OldPath) ?? new JsonArray();
            foreach (var n in arr)
            {
                if (n is JsonObject o && !string.IsNullOrEmpty(J.Str(o, "host", null)))
                    items.Add(Normalize((JsonObject)o.DeepClone()));
            }
        }

        static JsonArray Read(string path)
        {
            try
            {
                if (File.Exists(path)) return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonArray;
            }
            catch (Exception ex) { Log.Error("devices.json: " + ex.Message); }
            return null;
        }

        static JsonObject Normalize(JsonObject it)
        {
            if (string.IsNullOrEmpty(J.Str(it, "id", null))) it["id"] = Guid.NewGuid().ToString("N");
            if (!it.ContainsKey("type")) it["type"] = "pc";
            if (!it.ContainsKey("name")) it["name"] = J.Str(it, "host", "");
            if (!it.ContainsKey("port")) it["port"] = J.Str(it, "type", "pc") == "pc" ? AppInfo.DefaultPort : 5555;
            if (!it.ContainsKey("last")) it["last"] = 0;
            if (!it.ContainsKey("pw")) it["pw"] = null;
            if (!it.ContainsKey("audio")) it["audio"] = false;
            var pw = J.Str(it, "pw", null);
            if (!string.IsNullOrEmpty(pw) && !pw.StartsWith("dpapi:") && !pw.StartsWith("hex:")) it["pw"] = "dpapi:" + pw;
            return it;
        }

        void Save()
        {
            try
            {
                Directory.CreateDirectory(AppInfo.AppDir);
                var arr = new JsonArray();
                foreach (var it in items) arr.Add((JsonNode)it.DeepClone());
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, arr.ToJsonString(new JsonSerializerOptions
                {
                    WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }), new UTF8Encoding(false));
                File.Move(tmp, FilePath, true);
            }
            catch (Exception ex) { Log.Error("devices.json save: " + ex.Message); }
        }

        JsonObject GetO(string id) => items.FirstOrDefault(i => J.Str(i, "id", "") == id);

        public Device Get(string id)
        {
            lock (lk)
            {
                var o = GetO(id);
                return o == null ? null : new Device((JsonObject)o.DeepClone());
            }
        }

        JsonObject FindO(string kind, string host, int port) => items.FirstOrDefault(i =>
            J.Str(i, "type", "pc") == kind && J.Str(i, "host", "") == host && J.Long(i, "port", 0) == port);

        public Device Find(string kind, string host, int port)
        {
            lock (lk)
            {
                var o = FindO(kind, host, port);
                return o == null ? null : new Device((JsonObject)o.DeepClone());
            }
        }

        public List<Device> Snapshot()
        {
            lock (lk) return items.Select(i => new Device((JsonObject)i.DeepClone())).ToList();
        }

        public Device Add(string kind, string host, int port, string name = null, JsonObject extra = null)
        {
            lock (lk)
            {
                var it = FindO(kind, host, port);
                if (it == null)
                {
                    it = new JsonObject { ["type"] = kind, ["host"] = host, ["port"] = port, ["name"] = string.IsNullOrEmpty(name) ? host : name };
                    if (extra != null) foreach (var kv in extra.ToList()) it[kv.Key] = kv.Value?.DeepClone();
                    it = Normalize(it);
                    items.Insert(0, it);
                }
                else
                {
                    if (!string.IsNullOrEmpty(name)) it["name"] = name;
                    if (extra != null) foreach (var kv in extra.ToList()) it[kv.Key] = kv.Value?.DeepClone();
                }
                Save();
                return new Device((JsonObject)it.DeepClone());
            }
        }

        /// <summary>After a successful connection: update the time, move to the top, save/delete the password.</summary>
        public Device Touch(string id, string password = null, bool? remember = null)
        {
            lock (lk)
            {
                var it = GetO(id);
                if (it == null) return null;
                it["last"] = Fmt.UnixNow();
                if (remember == true && !string.IsNullOrEmpty(password)) it["pw"] = Settings.Protect(Encoding.UTF8.GetBytes(password));
                else if (remember == false) it["pw"] = null;
                items.Remove(it);
                items.Insert(0, it);
                Save();
                return new Device((JsonObject)it.DeepClone());
            }
        }

        public Device Update(string id, JsonObject kw)
        {
            lock (lk)
            {
                var it = GetO(id);
                if (it == null) return null;
                foreach (var kv in kw.ToList()) it[kv.Key] = kv.Value?.DeepClone();
                Save();
                return new Device((JsonObject)it.DeepClone());
            }
        }

        public void Remove(string id)
        {
            lock (lk)
            {
                items = items.Where(i => J.Str(i, "id", "") != id).ToList();
                Save();
            }
        }

        public static string UnprotectText(string s)
        {
            var b = Settings.Unprotect(s);
            return b == null ? null : Encoding.UTF8.GetString(b);
        }
    }

    // ====================================================================== Windows
    static class WinUtil
    {
        public const string TaskName = "SamirBeam";
        const string UacKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";

        public static void OpenFolder(string path)
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception ex) { Log.Error("open folder: " + ex.Message); }
        }

        /// <summary>Runs a program and returns (exit code, output). Never throws.</summary>
        public static (int Code, string Out) Run(string exe, string args, int timeoutMs = 15000, IDictionary<string, string> env = null)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                };
                if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
                using var p = Process.Start(psi);
                var so = p.StandardOutput.ReadToEndAsync();
                var se = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(true); } catch { }
                    return (-1, "timeout");
                }
                p.WaitForExit();
                return (p.ExitCode, ((so.Result ?? "") + (se.Result ?? "")).Trim());
            }
            catch (Exception ex)
            {
                return (-1, ex.Message);
            }
        }

        /// <summary>Runs a program through UAC (admin) and waits. Exit code; null if UAC was declined.</summary>
        public static int? RunElevated(string exe, string args, int timeoutMs = 60000)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                });
                if (p == null) return 0;
                if (!p.WaitForExit(timeoutMs)) return -1;
                return p.ExitCode;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;                    // the user pressed "No" in UAC
            }
            catch (Exception ex)
            {
                Log.Error("elevated run: " + ex.Message);
                return null;
            }
        }

        // ------------------------------------------------ Administrator mode (scheduled task, highest privileges)
        public static bool AdminModeEnabled()
        {
            var (code, _) = Run("schtasks.exe", $"/Query /TN \"{TaskName}\"", 10000);
            return code == 0;
        }

        public static bool SetAdminMode(bool on)
        {
            // one UAC prompt for everything: the logon task (SamirBeam as admin) + the SYSTEM service that lets
            // the UAC "Yes/No" buttons be clicked remotely (Helper.cs)
            var exe = Environment.ProcessPath ?? "";
            var lines = new List<string> { "@echo off" };
            if (on)
            {
                var user = Environment.GetEnvironmentVariable("USERNAME") ?? "";
                var dom = Environment.GetEnvironmentVariable("USERDOMAIN") ?? "";
                var ru = dom.Length > 0 ? dom + "\\" + user : user;
                lines.Add($"schtasks /Create /F /TN \"{TaskName}\" /SC ONLOGON /RL HIGHEST /IT /RU \"{ru}\" /TR \"\\\"{exe}\\\" --tray\"");
                lines.Add("if errorlevel 1 exit /b 1");
                lines.Add($"sc stop {HelperService.Name} >nul 2>&1");
                lines.Add($"sc delete {HelperService.Name} >nul 2>&1");
                lines.Add("ping -n 2 127.0.0.1 >nul");
                lines.Add($"sc create {HelperService.Name} binPath= \"\\\"{exe}\\\" --service\" start= auto obj= LocalSystem DisplayName= \"SamirBeam\"");
                lines.Add($"sc description {HelperService.Name} \"SamirBeam: UAC and admin windows can be controlled remotely\"");
                lines.Add($"sc failure {HelperService.Name} reset= 60 actions= restart/2000/restart/5000/restart/10000");
                lines.Add($"sc start {HelperService.Name}");
            }
            else
            {
                lines.Add($"schtasks /Delete /F /TN \"{TaskName}\"");
                lines.Add($"sc stop {HelperService.Name} >nul 2>&1");
                lines.Add($"sc delete {HelperService.Name} >nul 2>&1");
            }
            lines.Add("exit /b 0");
            var cmd = Path.Combine(Path.GetTempPath(), "samirbeam-admin-mode.cmd");
            try { File.WriteAllLines(cmd, lines, new UTF8Encoding(false)); }
            catch { return false; }
            var code = RunElevated("cmd.exe", $"/c \"\"{cmd}\"\"");
            try { File.Delete(cmd); } catch { }
            if (code != 0) return false;
            if (on)
            {
                try { Autostart.Set(false); } catch { }      // the normal autostart must not beat the admin instance
            }
            return true;
        }

        public static bool HelperServiceInstalled()
        {
            var (code, _) = Run("sc.exe", $"query {HelperService.Name}", 8000);
            return code == 0;
        }

        /// <summary>Already elevated (Administrator mode): install/start the SYSTEM input-helper service without
        /// asking UAC again — for computers where the mode was turned on by an older version.</summary>
        public static void EnsureHelperService()
        {
            if (!Elevation.IsAdmin) return;
            var exe = Environment.ProcessPath ?? "";
            if (!HelperServiceInstalled())
            {
                var (c, o) = Run("sc.exe", $"create {HelperService.Name} binPath= \"\\\"{exe}\\\" --service\" start= auto obj= LocalSystem DisplayName= \"SamirBeam\"", 15000);
                if (c != 0) { Log.Error("service create: " + o.Trim()); return; }
                Run("sc.exe", $"failure {HelperService.Name} reset= 60 actions= restart/2000/restart/5000/restart/10000", 8000);
                Log.Error("input helper service installed");
            }
            Run("sc.exe", $"start {HelperService.Name}", 15000);      // "already running" is fine
        }

        /// <summary>Runs the task 2 s later (after this copy closes) — opens as admin without a UAC prompt.</summary>
        public static bool RestartAsAdmin()
        {
            try
            {
                Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 2 /nobreak >nul & schtasks /Run /TN \"{TaskName}\"")
                {
                    UseShellExecute = false, CreateNoWindow = true,
                });
                return true;
            }
            catch { return false; }
        }

        // UAC "Yes/No" normally appears on the SECURE desktop that no program can see or click.
        public static bool UacSecureDesktop()
        {
            try
            {
                using var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(UacKey);
                var v = k?.GetValue("PromptOnSecureDesktop");
                return v == null || Convert.ToInt32(v) != 0;
            }
            catch { return true; }
        }

        public static bool SetUacSecureDesktop(bool on)
        {
            int val = on ? 1 : 0;
            if (Elevation.IsAdmin)
            {
                try
                {
                    using var k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(UacKey, true);
                    k.SetValue("PromptOnSecureDesktop", val, RegistryValueKind.DWord);
                    return true;
                }
                catch { return false; }
            }
            return RunElevated("reg.exe", $"add \"HKLM\\{UacKey}\" /v PromptOnSecureDesktop /t REG_DWORD /d {val} /f") == 0;
        }

        // ------------------------------------------------ components (first-run check)
        static bool InstalledBySetup() => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

        public static bool FirewallOk()
        {
            try
            {
                var (code, outp) = Run("netsh.exe", "advfirewall firewall show rule name=all verbose", 20000);
                if (code != 0 && string.IsNullOrEmpty(outp)) return true;          // can't tell — don't nag
                return outp.IndexOf(Environment.ProcessPath ?? "?", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return true; }
        }

        public static bool FixFirewall()
        {
            var prog = Environment.ProcessPath;
            var cmd = $"/c netsh advfirewall firewall delete rule name=\"SamirBeam C#\" program=\"{prog}\" >nul 2>&1 & " +
                      $"netsh advfirewall firewall delete rule name=\"SamirBeam\" program=\"{prog}\" >nul 2>&1 & " +
                      $"netsh advfirewall firewall add rule name=\"SamirBeam\" dir=in action=allow program=\"{prog}\" enable=yes profile=any";
            return RunElevated("cmd.exe", cmd) == 0 && FirewallOk();
        }

        static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        static HttpClient HttpC()
        {
            if (!Http.DefaultRequestHeaders.Contains("User-Agent")) Http.DefaultRequestHeaders.Add("User-Agent", "SamirBeam");
            return Http;
        }

        /// <summary>Downloads a file with progress (got, total).</summary>
        public static void Download(string url, string dst, Action<long, long> progress)
        {
            using var resp = HttpC().GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? 0;
            using var src = resp.Content.ReadAsStream();
            using var f = File.Create(dst);
            var buf = new byte[256 * 1024];
            long got = 0;
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                f.Write(buf, 0, n);
                got += n;
                progress?.Invoke(got, total);
            }
        }

        public static string GetText(string url) => HttpC().GetStringAsync(url).GetAwaiter().GetResult();

        static string[] ShortcutPaths()
        {
            var desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var progs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Windows", "Start Menu", "Programs");
            return new[] { Path.Combine(desk, "SamirBeam.lnk"), Path.Combine(progs, "SamirBeam.lnk") };
        }

        public static bool ShortcutOk()
        {
            if (InstalledBySetup()) return true;            // the installer manages shortcuts (the user chose)
            if (File.Exists(ShortcutPaths()[0])) return true;
            var pub = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "SamirBeam.lnk");
            return File.Exists(pub);
        }

        public static bool FixShortcut()
        {
            var exe = (Environment.ProcessPath ?? "").Replace("'", "''");
            var dir = Path.GetDirectoryName(exe) ?? "";
            var sb = new StringBuilder("$ws = New-Object -ComObject WScript.Shell");
            foreach (var p0 in ShortcutPaths())
            {
                var p = p0.Replace("'", "''");
                sb.Append($"; $s = $ws.CreateShortcut('{p}'); $s.TargetPath = '{exe}'; $s.WorkingDirectory = '{dir}'; $s.IconLocation = '{exe},0'; $s.Save()");
            }
            var (code, _) = Run("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"" + sb.ToString().Replace("\"", "\\\"") + "\"", 30000);
            return code == 0 && ShortcutOk();
        }

        /// <summary>Missing component keys (in the order they're offered), minus the declined ones.</summary>
        public static List<string> MissingComponents(IEnumerable<string> skipped)
        {
            var outp = new List<string>();
            if (!FirewallOk()) outp.Add("firewall");
            if (!ShortcutOk()) outp.Add("shortcut");
            var sk = new HashSet<string>(skipped ?? Array.Empty<string>());
            return outp.Where(k => !sk.Contains(k)).ToList();
        }
    }

    // ====================================================================== phone: adb + scrcpy
    static class PhoneTools
    {
        public static readonly string ScrcpyHome = Path.Combine(AppInfo.AppDir, "scrcpy");

        static IEnumerable<string> SearchDirs(string custom)
        {
            if (!string.IsNullOrEmpty(custom)) yield return custom;
            var bas = AppContext.BaseDirectory;
            yield return Path.Combine(bas, "scrcpy");
            yield return bas;
            if (Directory.Exists(ScrcpyHome))
                foreach (var d in Directory.GetDirectories(ScrcpyHome).OrderByDescending(x => x, StringComparer.Ordinal))
                    yield return d;
            yield return ScrcpyHome;
        }

        public static (string Scrcpy, string Adb) Find(string custom)
        {
            foreach (var d in SearchDirs(custom))
            {
                var s = Path.Combine(d, "scrcpy.exe");
                var a = Path.Combine(d, "adb.exe");
                if (File.Exists(s) && File.Exists(a)) return (s, a);
            }
            string ws = Which("scrcpy.exe"), wa = Which("adb.exe");
            if (ws != null && wa != null) return (ws, wa);
            return (null, null);
        }

        public static string Which(string exe)
        {
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (string.IsNullOrWhiteSpace(d)) continue;
                try
                {
                    var p = Path.Combine(d.Trim('"'), exe);
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            return null;
        }

        /// <summary>Downloads the latest scrcpy from GitHub into %APPDATA%\SamirRemote\scrcpy.</summary>
        public static (string Scrcpy, string Adb) DownloadScrcpy(Action<long, long> progress)
        {
            var rel = JsonNode.Parse(WinUtil.GetText("https://api.github.com/repos/Genymobile/scrcpy/releases/latest")) as JsonObject;
            JsonObject asset = null;
            if (rel?["assets"] is JsonArray assets)
                foreach (var a in assets)
                    if (a is JsonObject ao && (J.Str(ao, "name", "") ?? "").Contains("win64") && J.Str(ao, "name", "").EndsWith(".zip"))
                    {
                        asset = ao;
                        break;
                    }
            if (asset == null) throw new Exception("scrcpy Windows build not found");
            Directory.CreateDirectory(ScrcpyHome);
            var tmp = Path.Combine(Path.GetTempPath(), J.Str(asset, "name", "scrcpy.zip"));
            WinUtil.Download(J.Str(asset, "browser_download_url", ""), tmp, progress);
            ExtractSafe(tmp, ScrcpyHome);
            try { File.Delete(tmp); } catch { }
            return Find("");
        }

        public static void ExtractSafe(string zip, string root)
        {
            var rootAbs = Path.GetFullPath(root);
            using var z = ZipFile.OpenRead(zip);
            foreach (var e in z.Entries)
            {
                var target = Path.GetFullPath(Path.Combine(rootAbs, e.FullName));
                if (!target.StartsWith(rootAbs + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && target != rootAbs)
                    throw new Exception("the zip file looks suspicious");
            }
            foreach (var e in z.Entries)
            {
                var target = Path.GetFullPath(Path.Combine(rootAbs, e.FullName));
                if (e.FullName.EndsWith("/") || e.FullName.EndsWith("\\"))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                e.ExtractToFile(target, true);
            }
        }

        public static (bool Ok, string Out) Pair(string adb, string host, int pairPort, string code)
        {
            var (rc, outp) = WinUtil.Run(adb, $"pair {host}:{pairPort} {code}", 30000);
            return (rc == 0 && outp.ToLowerInvariant().Contains("success"), outp);
        }

        public static (bool Ok, string Out, string Serial) Connect(string adb, string host, int port)
        {
            var serial = $"{host}:{port}";
            var (rc, outp) = WinUtil.Run(adb, "connect " + serial, 25000);
            var low = outp.ToLowerInvariant();
            bool ok = rc == 0 && low.Contains("connected to") && !low.Contains("failed") && !low.Contains("unable");
            return (ok, outp, serial);
        }

        public static Process LaunchScrcpy(string scrcpy, string adb, string serial, string title, bool audio)
        {
            var args = $"-s {serial} --window-title \"{title.Replace("\"", "'")}\" --video-bit-rate 6M --max-size 1600 --max-fps 30";
            if (!audio) args += " --no-audio";
            var psi = new ProcessStartInfo(scrcpy, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(scrcpy) ?? "",
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            psi.Environment["ADB"] = adb;              // make scrcpy use the same adb
            return Process.Start(psi);
        }
    }

    // ====================================================================== phone: automatic setup over USB
    static class AdbSetup
    {
        const string Pkg = "az.samir.remote";
        const string Service = Pkg + "/" + Pkg + ".RemoteInputService";

        static IEnumerable<string> Candidates()
        {
            yield return Path.Combine(AppInfo.AppDir, "platform-tools", "adb.exe");
            yield return Path.Combine(AppContext.BaseDirectory, "platform-tools", "adb.exe");
            var local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
            if (!string.IsNullOrEmpty(local)) yield return Path.Combine(local, "Android", "Sdk", "platform-tools", "adb.exe");
            var w = PhoneTools.Which("adb.exe");
            if (w != null) yield return w;
        }

        public static string FindAdb() => Candidates().FirstOrDefault(File.Exists);

        static string DownloadAdb(Action<string> log)
        {
            log(L.T("ADB yüklənir (Google-un rəsmi aləti, ~7 MB)…", "Downloading ADB (Google's official tool, ~7 MB)…"));
            var tmp = Path.Combine(Path.GetTempPath(), "platform-tools-latest-windows.zip");
            WinUtil.Download("https://dl.google.com/android/repository/platform-tools-latest-windows.zip", tmp, null);
            Directory.CreateDirectory(AppInfo.AppDir);
            PhoneTools.ExtractSafe(tmp, AppInfo.AppDir);          // the zip's top folder is "platform-tools"
            try { File.Delete(tmp); } catch { }
            return FindAdb() ?? throw new Exception("adb.exe not found after download");
        }

        static (int, string) Shell(string adb, string serial, string cmd) =>
            WinUtil.Run(adb, $"-s {serial} shell \"{cmd.Replace("\"", "\\\"")}\"", 20000);

        static bool Ok(int code, string outp)
        {
            var low = outp.ToLowerInvariant();
            return code == 0 && !new[] { "exception", "error", "unknown", "not found", "denied", "failure" }.Any(w => low.Contains(w));
        }

        static List<(string Name, bool Ok)> SetupPhone(string adb, string serial, Action<string> log)
        {
            var results = new List<(string, bool)>();

            void Step(string name, string[] cmds, Func<bool> check = null)
            {
                bool good = false;
                foreach (var c in cmds)
                {
                    var (code, outp) = Shell(adb, serial, c);
                    if (Ok(code, outp))
                    {
                        good = true;
                        break;
                    }
                }
                if (check != null)
                {
                    try { good = check(); } catch { }
                }
                results.Add((name, good));
                log((good ? "✓ " : "• ") + name);
            }

            int sdk = 0;
            var (sc, so) = Shell(adb, serial, "getprop ro.build.version.sdk");
            if (sc == 0) int.TryParse(so.Trim(), out sdk);
            var brand = Shell(adb, serial, "getprop ro.product.brand").Item2.Trim().ToLowerInvariant();

            if (sdk >= 33)
                Step(L.T("Məhdud ayarlara icazə", "Allow restricted settings"), new[] { $"appops set {Pkg} ACCESS_RESTRICTED_SETTINGS allow" });

            var cur = Shell(adb, serial, "settings get secure enabled_accessibility_services").Item2.Trim();
            var list = cur.Split(':').Where(s => s.Length > 0 && s != "null" && !s.Equals(Service, StringComparison.OrdinalIgnoreCase)).ToList();
            list.Add(Service);
            var value = string.Join(":", list);
            Step(L.T("İdarə icazəsi (Əlçatanlıq)", "Control permission (Accessibility)"),
                 new[] { $"settings put secure enabled_accessibility_services '{value}'" },
                 () => Shell(adb, serial, "settings get secure enabled_accessibility_services").Item2.ToLowerInvariant().Contains(Service.ToLowerInvariant()));
            Shell(adb, serial, "settings put secure accessibility_enabled 1");

            if (sdk >= 33)
                Step(L.T("Bildiriş icazəsi", "Notification permission"), new[] { $"pm grant {Pkg} android.permission.POST_NOTIFICATIONS" });
            Step(L.T("Mikrofon (telefonun səsi)", "Microphone (phone sound)"), new[] { $"pm grant {Pkg} android.permission.RECORD_AUDIO" });

            Step(L.T("Batareya məhdudiyyəti söndürüldü", "Battery optimization turned off"), new[] { $"dumpsys deviceidle whitelist +{Pkg}" });
            Shell(adb, serial, $"cmd appops set {Pkg} RUN_ANY_IN_BACKGROUND allow");
            Shell(adb, serial, $"cmd appops set {Pkg} RUN_IN_BACKGROUND allow");

            Step(L.T("Digər tətbiqlərin üstündə göstər", "Display over other apps"), new[] { $"appops set {Pkg} SYSTEM_ALERT_WINDOW allow" });
            if (brand.Contains("xiaomi") || brand.Contains("redmi") || brand.Contains("poco"))
            {
                Step(L.T("Arxa fonda pəncərə (Xiaomi)", "Background pop-ups (Xiaomi)"), new[] { $"appops set {Pkg} 10021 allow" });
                Shell(adb, serial, $"appops set {Pkg} 10020 allow");
            }
            if (sdk >= 34)
                Step(L.T("Tam ekran sorğu", "Full-screen request"), new[] { $"appops set {Pkg} USE_FULL_SCREEN_INTENT allow" });

            if (sdk >= 30)
                Step(L.T("Fayllara icazə", "File access"), new[] { $"appops set {Pkg} MANAGE_EXTERNAL_STORAGE allow" });
            else
            {
                Step(L.T("Fayllara icazə", "File access"), new[] { $"pm grant {Pkg} android.permission.WRITE_EXTERNAL_STORAGE" });
                Shell(adb, serial, $"pm grant {Pkg} android.permission.READ_EXTERNAL_STORAGE");
            }
            Step(L.T("Ekran paylaşımı sualı", "Screen-sharing question"), new[] { $"appops set {Pkg} PROJECT_MEDIA allow" });
            return results;
        }

        /// <summary>The whole flow on a background thread: adb → device → permissions. done(ok, message).</summary>
        public static void Flow(Action<string> log, Action<bool, string> done)
        {
            new Thread(() =>
            {
                try
                {
                    var adb = FindAdb() ?? DownloadAdb(log);
                    WinUtil.Run(adb, "start-server", 30000);
                    log(L.T("Telefon axtarılır (USB)…", "Looking for the phone (USB)…"));
                    var deadline = Clock.Now() + 90;
                    string serial = null;
                    var told = new HashSet<string>();
                    while (Clock.Now() < deadline)
                    {
                        var (_, outp) = WinUtil.Run(adb, "devices", 15000);
                        var devs = new List<(string Serial, string State)>();
                        foreach (var line in outp.Split('\n').Skip(1))
                        {
                            var parts = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 2) devs.Add((parts[0], parts[1]));
                        }
                        var ready = devs.Where(d => d.State == "device").ToList();
                        if (ready.Count > 0)
                        {
                            serial = ready[0].Serial;
                            break;
                        }
                        if (devs.Any(d => d.State == "unauthorized") && told.Add("unauth"))
                            log(L.T("Telefonda “USB sazlamaya icazə verilsin?” pəncərəsi çıxıb → “İcazə ver” bas.",
                                    "On the phone “Allow USB debugging?” appeared → tap “Allow”."));
                        if (devs.Count == 0 && told.Add("none"))
                            log(L.T("Telefon görünmür. Kabeli qoş və telefonda “USB sazlama” açıq olsun " +
                                    "(Ayarlar → Telefon haqqında → “Versiya nömrəsi”nə 7 dəfə toxun → Tərtibatçı seçimləri → USB sazlama).",
                                    "No phone found. Plug in the cable and turn on “USB debugging” on the phone " +
                                    "(Settings → About phone → tap “Build number” 7 times → Developer options → USB debugging)."));
                        Thread.Sleep(2000);
                    }
                    if (serial == null)
                    {
                        done(false, L.T("Telefon tapılmadı (90 saniyə).", "No phone found (90 seconds)."));
                        return;
                    }
                    var (_, pk) = Shell(adb, serial, "pm list packages " + Pkg);
                    if (!pk.Contains("package:" + Pkg))
                    {
                        done(false, L.T("Bu telefonda SamirBeam qurulmayıb — əvvəlcə APK-nı qur.",
                                        "SamirBeam isn't installed on this phone — install the APK first."));
                        return;
                    }
                    var model = Shell(adb, serial, "getprop ro.product.model").Item2.Trim();
                    log(L.T("Telefon: ", "Phone: ") + model);
                    var res = SetupPhone(adb, serial, log);
                    int good = res.Count(r => r.Ok);
                    done(true, L.T($"Hazırdır: {good} / {res.Count} icazə verildi.", $"Done: {good} / {res.Count} permissions granted."));
                }
                catch (Exception e)
                {
                    done(false, L.T("Alınmadı: ", "Failed: ") + e.Message);
                }
            }) { IsBackground = true, Name = "adb-setup" }.Start();
        }
    }
}
