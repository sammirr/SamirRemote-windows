// Settings in %APPDATA%\SamirRemote\settings.json — the SAME file and format as the Python version,
// so the name, password, access mode and language carry over. Unknown keys are kept as they are.
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace SamirBeam
{
    sealed class HostSettings
    {
        public string Mode;
        public byte[] Salt;       // null = no password set
        public byte[] Key;        // PBKDF2 result (decrypted)
        public string Name;
        public string Inbox;
        public bool TlsRequired;
        // trusted devices (Trust.cs)
        public TrustStore Trust;          // null = feature off (e.g. tests without a store)
        public bool TrustEnabled;
        public bool TrustSkipAsk;         // a trusted device doesn't wait for "Allow" either
        public int TrustDays;             // 0 = never expires
        public string Hid;                // this computer's device id
    }

    sealed class Settings
    {
        public static readonly string FilePath = Path.Combine(AppInfo.AppDir, "settings.json");
        readonly object lk = new object();
        readonly JsonObject data;
        HostSettings cache;
        public readonly TrustStore Trust = new TrustStore(TrustStore.DefaultPath);

        public Settings()
        {
            JsonObject loaded = null;
            try
            {
                if (File.Exists(FilePath))
                    loaded = JsonNode.Parse(File.ReadAllText(FilePath, Encoding.UTF8)) as JsonObject;
            }
            catch (Exception ex)
            {
                Log.Error("settings.json could not be read: " + ex.Message);
            }
            data = loaded ?? new JsonObject();
            var m = Str("mode", AppInfo.ModePassword);
            if (m != AppInfo.ModePassword && m != AppInfo.ModeAsk && m != AppInfo.ModeBoth)
                data["mode"] = AppInfo.ModePassword;
            if (!data.ContainsKey("lang")) data["lang"] = "en";     // new install → English first
        }

        // ------------------------------------------------ typed access
        public string Str(string key, string def = "")
        {
            lock (lk) return J.Str(data, key, def) ?? def;
        }

        public bool Bool(string key, bool def)
        {
            lock (lk) return data.ContainsKey(key) ? J.Bool(data, key, def) : def;
        }

        public int Int(string key, int def)
        {
            lock (lk) return data.ContainsKey(key) ? (int)J.Long(data, key, def) : def;
        }

        public void Set(string key, JsonNode value)
        {
            lock (lk)
            {
                data[key] = value;
                cache = null;
                Save();
            }
        }

        void Save()
        {
            try
            {
                Directory.CreateDirectory(AppInfo.AppDir);
                var tmp = FilePath + ".tmp";
                var opts = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
                File.WriteAllText(tmp, data.ToJsonString(opts), new UTF8Encoding(false));
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Error("settings.json could not be saved: " + ex.Message);
            }
        }

        // ------------------------------------------------ fields
        public string Mode => Str("mode", AppInfo.ModePassword);
        public int Port => Int("port", AppInfo.DefaultPort);
        public bool HostEnabled => Bool("host_enabled", true);
        public bool Clipboard => Bool("clipboard", true);
        public bool TrayOnClose => Bool("tray_on_close", true);
        public bool TlsRequired => Bool("tls_required", false);
        public string Lang => Str("lang", "en") == "az" ? "az" : "en";
        public bool TrustEnabled => Bool("trust_enabled", true);
        public bool TrustSkipAsk => Bool("trust_skip_ask", true);
        public int TrustDays => Math.Max(0, Int("trust_days", 0));

        public string DisplayName
        {
            get
            {
                var n = Str("name", "");
                return string.IsNullOrWhiteSpace(n) ? Net.HostName() : n;
            }
        }

        public static string DefaultInbox =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "SamirRemote faylları");

        public string Inbox
        {
            get
            {
                var s = Str("inbox", "");
                return string.IsNullOrWhiteSpace(s) ? DefaultInbox : s;
            }
        }

        public bool HasPassword => !string.IsNullOrEmpty(Str("salt", "")) && !string.IsNullOrEmpty(Str("key", ""));

        public void SetPassword(string password)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var key = Auth.DeriveKey(password, salt);
            lock (lk)
            {
                data["salt"] = Hex.Of(salt);
                data["key"] = Protect(key);
                cache = null;
                Save();
            }
        }

        /// <summary>For the host — called on every connection, so it is cached.</summary>
        public HostSettings ForHost()
        {
            lock (lk)
            {
                if (cache == null)
                {
                    var saltHex = J.Str(data, "salt", null);
                    var keyStr = J.Str(data, "key", null);
                    byte[] key = string.IsNullOrEmpty(keyStr) ? null : Unprotect(keyStr);
                    byte[] salt = string.IsNullOrEmpty(saltHex) ? null : Hex.Parse(saltHex);
                    cache = new HostSettings
                    {
                        Mode = J.Str(data, "mode", AppInfo.ModePassword),
                        Salt = key != null ? salt : null,
                        Key = key,
                        Name = DisplayNameUnlocked(),
                        Inbox = InboxUnlocked(),
                        TlsRequired = J.Bool(data, "tls_required", false),
                        Trust = Trust,
                        TrustEnabled = !data.ContainsKey("trust_enabled") || J.Bool(data, "trust_enabled", true),
                        TrustSkipAsk = !data.ContainsKey("trust_skip_ask") || J.Bool(data, "trust_skip_ask", true),
                        TrustDays = Math.Max(0, (int)J.Long(data, "trust_days", 0)),
                        Hid = HidSafe(),
                    };
                }
                return cache;
            }
        }

        static string HidSafe()
        {
            try { return DeviceIdentity.Id; }
            catch (Exception ex)
            {
                Log.Error("device key: " + ex.Message);
                return null;                       // no key → trusted devices off for this run
            }
        }

        string DisplayNameUnlocked()
        {
            var n = J.Str(data, "name", "");
            return string.IsNullOrWhiteSpace(n) ? Net.HostName() : n;
        }

        string InboxUnlocked()
        {
            var s = J.Str(data, "inbox", "");
            return string.IsNullOrWhiteSpace(s) ? DefaultInbox : s;
        }

        // ------------------------------------------------ DPAPI (only this Windows user can decrypt) — "dpapi:" + base64
        public static string Protect(byte[] b) =>
            "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(b, null, DataProtectionScope.CurrentUser));

        public static byte[] Unprotect(string s)
        {
            if (string.IsNullOrEmpty(s)) return null;
            try
            {
                if (s.StartsWith("dpapi:"))
                    return ProtectedData.Unprotect(Convert.FromBase64String(s.Substring(6)), null, DataProtectionScope.CurrentUser);
                if (s.StartsWith("hex:"))
                    return Hex.Parse(s.Substring(4));
            }
            catch (Exception ex)
            {
                Log.Error("password key could not be decrypted: " + ex.Message);
            }
            return null;
        }
    }

    /// <summary>Start with Windows — the same registry value as the Python version ("SamirRemote"),
    /// so turning it on here replaces the old Python start entry instead of starting both.</summary>
    static class Autostart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "SamirRemote";

        static string Command => "\"" + Environment.ProcessPath + "\" --tray";

        public static bool Get()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                return k?.GetValue(RunName) != null;
            }
            catch { return false; }
        }

        public static void Set(bool on)
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (on) k.SetValue(RunName, Command);
            else if (k.GetValue(RunName) != null) k.DeleteValue(RunName, false);
        }

        /// <summary>The registered program path (between the first pair of quotes).</summary>
        static string RegisteredExe()
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            var cur = k?.GetValue(RunName) as string;
            if (string.IsNullOrEmpty(cur)) return null;
            if (cur.StartsWith("\""))
            {
                int end = cur.IndexOf('"', 1);
                if (end > 1) return cur.Substring(1, end - 1);
            }
            return cur.Split(' ')[0];
        }

        /// <summary>Only when the registered program no longer exists (it was moved) — point the entry at this exe.
        /// A working entry of another copy (e.g. the Python version) is left alone: the user decides with the switch.</summary>
        public static void Refresh()
        {
            try
            {
                if (!Get()) return;
                var exe = RegisteredExe();
                if (exe != null && !File.Exists(exe)) Set(true);
            }
            catch { }
        }

        /// <summary>Does the entry start THIS exe?</summary>
        public static bool IsThisExe()
        {
            try
            {
                var exe = RegisteredExe();
                return exe != null && string.Equals(Path.GetFullPath(exe), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }
}
