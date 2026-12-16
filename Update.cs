// Updates from GitHub: the newest release of sammirr/SamirRemote-windows → SamirBeam-Setup-<version>.exe.
// The normal web page is asked first (no 60-per-hour API limit), the API only as a fallback.
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace SamirBeam
{
    static class Updater
    {
        public const string Repo = "sammirr/SamirRemote-windows";

        public sealed class Release
        {
            public string Version, Url, Name;
        }

        static HttpClient Client(bool redirects)
        {
            var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = redirects }) { Timeout = TimeSpan.FromSeconds(redirects ? 600 : 15) };
            h.DefaultRequestHeaders.Add("User-Agent", "SamirBeam");
            return h;
        }

        static string AssetName(string ver) => $"SamirBeam-Setup-{ver}.exe";

        static string VerOf(string tag)
        {
            var v = (tag ?? "").Trim();
            if (v.StartsWith("v") || v.StartsWith("V")) v = v.Substring(1);
            return v.Length > 0 && char.IsDigit(v[0]) && v.All(c => char.IsDigit(c) || c == '.') ? v : null;
        }

        /// <summary>The newest release, or null (no internet / nothing published). Never throws.</summary>
        public static Release Latest()
        {
            // 1) github.com/…/releases/latest → 302 …/releases/tag/<tag>
            try
            {
                using var h = Client(false);
                using var r = h.GetAsync($"https://github.com/{Repo}/releases/latest").GetAwaiter().GetResult();
                var loc = r.Headers.Location?.ToString() ?? "";
                int i = loc.IndexOf("/releases/tag/", StringComparison.Ordinal);
                if ((int)r.StatusCode >= 300 && (int)r.StatusCode < 400 && i >= 0)
                {
                    var tag = WebUtility.UrlDecode(loc.Substring(i + "/releases/tag/".Length).Split('?')[0]);
                    var ver = VerOf(tag);
                    if (ver != null)
                        return new Release
                        {
                            Version = ver, Name = AssetName(ver),
                            Url = $"https://github.com/{Repo}/releases/download/{Uri.EscapeDataString(tag)}/{AssetName(ver)}",
                        };
                }
            }
            catch (Exception ex) { Log.Error("update check (web): " + ex.Message); }
            // 2) the API (limited to 60 per hour)
            try
            {
                using var h = Client(true);
                h.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
                var o = JsonNode.Parse(h.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest").GetAwaiter().GetResult()) as JsonObject;
                var ver = VerOf(J.Str(o, "tag_name", ""));
                if (ver != null && o?["assets"] is JsonArray assets)
                    foreach (var a in assets)
                    {
                        var n = J.Str(a as JsonObject, "name", "") ?? "";
                        if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && n.Contains("Setup"))
                            return new Release { Version = ver, Name = n, Url = J.Str(a as JsonObject, "browser_download_url", "") };
                    }
            }
            catch (Exception ex) { Log.Error("update check (api): " + ex.Message); }
            return null;
        }

        /// <summary>remote > local? (8.10 > 8.9)</summary>
        public static bool IsNewer(string remote, string local)
        {
            var a = (remote ?? "0").Split('.');
            var b = (local ?? "0").Split('.');
            for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
            {
                int x = i < a.Length && int.TryParse(a[i], out var xa) ? xa : 0;
                int y = i < b.Length && int.TryParse(b[i], out var yb) ? yb : 0;
                if (x != y) return x > y;
            }
            return false;
        }

        /// <summary>Downloads the Setup into %TEMP% and checks it's a whole program file. Returns its path.</summary>
        public static string Download(Release rel, Action<long, long> progress)
        {
            var dir = Path.Combine(Path.GetTempPath(), "SamirBeam-update");
            Directory.CreateDirectory(dir);
            var dst = Path.Combine(dir, rel.Name);
            var part = dst + ".part";
            using (var h = Client(true))
            using (var resp = h.GetAsync(rel.Url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? 0;
                using var src = resp.Content.ReadAsStream();
                using var f = File.Create(part);
                var buf = new byte[256 * 1024];
                long got = 0;
                int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    f.Write(buf, 0, n);
                    got += n;
                    progress?.Invoke(got, total);
                }
                if (total > 0 && got != total) throw new IOException(L.T("fayl tam endirilmədi", "the file wasn't fully downloaded"));
            }
            var fi = new FileInfo(part);
            if (fi.Length < 1_000_000) throw new IOException(L.T("endirilən fayl natamamdır", "the downloaded file is incomplete"));
            using (var fs = File.OpenRead(part))
                if (fs.ReadByte() != 'M' || fs.ReadByte() != 'Z') throw new IOException(L.T("endirilən fayl proqram deyil", "the downloaded file isn't a program"));
            File.Move(part, dst, true);
            return dst;
        }

        /// <summary>Starts the Setup silently; it closes this copy, installs over it and starts the new version.
        /// False if Windows (UAC) said no.</summary>
        public static bool RunSetup(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo(path, "/SILENT /SUPPRESSMSGBOXES /NORESTART /SP- /relaunch=1") { UseShellExecute = true });
                return true;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }
    }
}
