// SamirBeam for Windows (C#) — shared constants, language, log, JSON and path helpers.
// Protocol v3 — byte-for-byte compatible with the Python version (app/common.py) and the Android APK.
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SamirBeam
{
    static class AppInfo
    {
        public const string Name = "SamirBeam";
        // The version is set automatically by GitHub Actions on every build (8.<build number>) —
        // nothing has to be edited by hand. A local build without it shows the csproj version.
        public static readonly string Version = ReadVersion();

        static string ReadVersion()
        {
            try
            {
                var asm = System.Reflection.Assembly.GetEntryAssembly() ?? typeof(AppInfo).Assembly;
                var info = (System.Reflection.AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                    asm, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
                var v = info?.InformationalVersion;
                if (!string.IsNullOrEmpty(v))
                {
                    int plus = v.IndexOf('+');
                    return plus > 0 ? v.Substring(0, plus) : v;
                }
            }
            catch { }
            return "10.0";
        }
        public const int ProtoVersion = 3;
        public const int DefaultPort = 5900;
        public const int Chunk = 192 * 1024;              // file chunk size
        public const int ServerMaxMsg = 1024 * 1024;      // the largest message the host accepts
        public const int ClipboardMax = 1024 * 1024;
        public const int Pbkdf2Rounds = 200_000;
        public const int InstancePort = 47391;            // same as the Python version: only one of them runs at a time

        // %APPDATA%\SamirRemote — the same folder as the Python version (settings, password and log are shared)
        public static readonly string AppDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SamirRemote");

        public const string ModePassword = "password";    // password only — accepted automatically
        public const string ModeAsk = "ask";              // no password, "Allow" must be pressed here
        public const string ModeBoth = "both";            // password + approval
    }

    /// <summary>Interface language: "az" or "en". New installs start in English.</summary>
    static class L
    {
        public static volatile string Lang = "en";
        public static string T(string az, string en) => Lang == "az" ? az : en;
    }

    static class Clock
    {
        /// <summary>Monotonic seconds.</summary>
        public static double Now() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    }

    static class Log
    {
        static readonly object Lk = new object();

        /// <summary>%APPDATA%\SamirRemote\error.log — the same file the Python version writes.</summary>
        public static void Error(string text)
        {
            try
            {
                lock (Lk)
                {
                    Directory.CreateDirectory(AppInfo.AppDir);
                    File.AppendAllText(Path.Combine(AppInfo.AppDir, "error.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + text.TrimEnd() + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }

    /// <summary>JSON helpers. Output is compact UTF-8 (like Python json.dumps(ensure_ascii=False)).</summary>
    static class J
    {
        static readonly JsonSerializerOptions Opts = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false,
        };

        public static byte[] Bytes(JsonNode n) => Encoding.UTF8.GetBytes(n == null ? "null" : n.ToJsonString(Opts));

        public static JsonObject Parse(byte[] data)
        {
            if (data == null || data.Length == 0) return new JsonObject();
            try
            {
                return JsonNode.Parse(Encoding.UTF8.GetString(data)) as JsonObject ?? new JsonObject();
            }
            catch (JsonException)
            {
                return new JsonObject();
            }
        }

        public static string Str(JsonObject o, string key, string def = null)
        {
            try
            {
                var v = o?[key];
                if (v == null) return def;
                if (v is JsonValue jv && jv.TryGetValue(out string s)) return s;
                return v.ToJsonString();
            }
            catch { return def; }
        }

        public static long Long(JsonObject o, string key, long def = 0)
        {
            try
            {
                var v = o?[key] as JsonValue;
                if (v == null) return def;
                if (v.TryGetValue(out long l)) return l;
                if (v.TryGetValue(out double d)) return (long)d;
                if (v.TryGetValue(out bool b)) return b ? 1 : 0;
                if (v.TryGetValue(out string s) && long.TryParse(s, out long p)) return p;
            }
            catch { }
            return def;
        }

        /// <summary>True only for a JSON integer (Python: isinstance(v, int)).</summary>
        public static bool IsInt(JsonNode n, out long value)
        {
            value = 0;
            if (n is JsonValue v && v.GetValueKind() == JsonValueKind.Number)
            {
                if (v.TryGetValue(out long l)) { value = l; return true; }
                if (v.TryGetValue(out double d) && Math.Abs(d - Math.Round(d)) < 1e-9 && !v.ToJsonString().Contains('.'))
                {
                    value = (long)d;
                    return true;
                }
            }
            return false;
        }

        public static double Dbl(JsonObject o, string key, double def = 0)
        {
            try
            {
                var v = o?[key] as JsonValue;
                if (v == null) return def;
                if (v.TryGetValue(out double d)) return d;
                if (v.TryGetValue(out long l)) return l;
                if (v.TryGetValue(out string s) &&
                    double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double p))
                    return p;
            }
            catch { }
            return def;
        }

        public static bool Bool(JsonObject o, string key, bool def = false)
        {
            try
            {
                var v = o?[key] as JsonValue;
                if (v == null) return def;
                if (v.TryGetValue(out bool b)) return b;
                if (v.TryGetValue(out long l)) return l != 0;
            }
            catch { }
            return def;
        }

        public static bool Has(JsonObject o, string key) => o != null && o.ContainsKey(key);
    }

    static class Hex
    {
        public static string Of(byte[] b) => Convert.ToHexString(b ?? Array.Empty<byte>()).ToLowerInvariant();

        public static byte[] Parse(string s)
        {
            if (string.IsNullOrEmpty(s)) return Array.Empty<byte>();
            try { return Convert.FromHexString(s); }
            catch (FormatException) { return null; }
        }
    }

    static class Net
    {
        public static string HostName()
        {
            try { return Dns.GetHostName(); }
            catch { return "PC"; }
        }

        /// <summary>This computer's IPv4 addresses (local network first).</summary>
        public static List<string> LocalIps()
        {
            var ips = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var s = ua.Address.ToString();
                        if (s.StartsWith("127.") || s.StartsWith("169.254.") || ips.Contains(s)) continue;
                        ips.Add(s);
                    }
                }
            }
            catch { }
            return ips.OrderBy(ip => IsPrivateLan(ip) ? 0 : 1).ToList();
        }

        /// <summary>Home/office network address (192.168.x.x, 10.x.x.x, 172.16–31.x.x).</summary>
        public static bool IsPrivateLan(string ip)
        {
            if (!IPAddress.TryParse(ip, out var a) || a.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = a.GetAddressBytes();
            return b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
        }
    }

    /// <summary>Safe file paths (same rules as common.py).</summary>
    static class SafePath
    {
        static readonly Regex BadChars = new Regex("[<>:\"|?*\\x00-\\x1f]", RegexOptions.Compiled);
        static readonly HashSet<string> Reserved = BuildReserved();

        static HashSet<string> BuildReserved()
        {
            var h = new HashSet<string> { "CON", "PRN", "AUX", "NUL" };
            for (int i = 1; i <= 9; i++) { h.Add("COM" + i); h.Add("LPT" + i); }
            return h;
        }

        /// <summary>Splits an incoming relative path into safe parts. Throws ArgumentException if unsafe.</summary>
        public static List<string> RelParts(string rel)
        {
            if (string.IsNullOrEmpty(rel) || rel.Length > 1024)
                throw new ArgumentException(L.T("boş və ya çox uzun ad", "empty or too long name"));
            var parts = new List<string>();
            foreach (var raw in rel.Replace('\\', '/').Split('/'))
            {
                if (raw == "" || raw == ".") continue;
                if (raw == "..") throw new ArgumentException(L.T("'..' qadağandır", "'..' is not allowed"));
                var name = BadChars.Replace(raw, "_").TrimEnd(' ', '.');
                if (name.Length == 0) throw new ArgumentException(L.T("səhv ad", "invalid name"));
                if (Reserved.Contains(name.Split('.')[0].ToUpperInvariant())) name = "_" + name;
                if (name.Length > 200) name = name.Substring(0, 200);
                parts.Add(name);
            }
            if (parts.Count == 0) throw new ArgumentException(L.T("səhv ad", "invalid name"));
            return parts;
        }

        public static string Unique(string path)
        {
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            var dir = Path.GetDirectoryName(path) ?? "";
            var ext = Path.GetExtension(path);
            var bas = Path.GetFileNameWithoutExtension(path);
            for (int i = 2; ; i++)
            {
                var p = Path.Combine(dir, $"{bas} ({i}){ext}");
                if (!File.Exists(p) && !Directory.Exists(p)) return p;
            }
        }

        /// <summary>A unique file path inside baseDir (creates the sub-folders).</summary>
        public static string Join(string baseDir, string rel)
        {
            var parts = RelParts(rel);
            var baseAbs = Path.GetFullPath(baseDir).TrimEnd('\\', '/');
            var target = Path.GetFullPath(Path.Combine(new[] { baseAbs }.Concat(parts).ToArray()));
            if (!target.StartsWith(baseAbs + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(L.T("qovluqdan kənara çıxmaq qadağandır", "leaving the folder is not allowed"));
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            return Unique(target);
        }

        /// <summary>Files and folders → list of (absolute path, relative name, size). Same order as Python os.walk + sort.</summary>
        public static List<(string Path, string Rel, long Size)> Walk(IEnumerable<string> paths)
        {
            var outp = new List<(string, string, long)>();
            foreach (var p0 in paths)
            {
                if (string.IsNullOrEmpty(p0)) continue;
                string p;
                try { p = Path.GetFullPath(p0); } catch { continue; }
                if (File.Exists(p))
                {
                    long size = 0;
                    try { size = new FileInfo(p).Length; } catch { continue; }
                    outp.Add((p, Path.GetFileName(p), size));
                }
                else if (Directory.Exists(p))
                {
                    var trimmed = p.TrimEnd('\\', '/');
                    var rootName = Path.GetFileName(trimmed);
                    if (string.IsNullOrEmpty(rootName)) rootName = "disk";
                    WalkDir(p, p, rootName, outp);
                }
            }
            return outp;
        }

        static void WalkDir(string root, string dir, string rootName, List<(string, string, long)> outp)
        {
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(dir);
                dirs = Directory.GetDirectories(dir);
            }
            catch { return; }
            Array.Sort(files, StringComparer.Ordinal);
            Array.Sort(dirs, StringComparer.Ordinal);
            foreach (var f in files)
            {
                long size;
                try { size = new FileInfo(f).Length; } catch { continue; }
                var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                outp.Add((f, rootName + "/" + rel, size));
            }
            foreach (var d in dirs)
            {
                try
                {
                    // don't follow junctions / symbolic links (like os.walk)
                    if ((new DirectoryInfo(d).Attributes & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                WalkDir(root, d, rootName, outp);
            }
        }
    }
}
