// Trusted devices ("Etibarlı cihazlar").
//
// Every SamirBeam (Windows and phone) has its own key pair (ECDSA P-256). The private key never leaves the device
// (here: DPAPI-encrypted in %APPDATA%\SamirRemote\identity.json; on Android: the Android Keystore).
//
// Wire (protocol v3, only NEW optional fields — old versions ignore them and simply ask for the password):
//   N (host → client):  "trust": true, "hid": "<host device id>"          (the host supports trusted devices)
//   A (client → host):  "dpub": hex(SPKI DER public key), "dsig": hex(DER signature), "dkind": "pc"|"phone",
//                       "trust_req": true   (the client ticked "remember this device" in its password window)
//       signed text:    "SamirBeam-trust-v1\n" + <nonce hex from N> + "\n" + <hid>
//   H (host → client):  "trusted": true      (this device is trusted by the host now)
//   X code "trust_revoked": the client tried "trusted, no password" but the host no longer trusts it → ask the password.
//
// Device id = first 16 bytes (hex) of SHA-256(public key) — tied to the key, so it can't be borrowed.
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SamirBeam
{
    static class TrustProto
    {
        public const string Prefix = "SamirBeam-trust-v1";

        public static byte[] Message(string nonceHex, string hid) =>
            Encoding.UTF8.GetBytes(Prefix + "\n" + (nonceHex ?? "").ToLowerInvariant() + "\n" + (hid ?? ""));

        public static string IdOf(byte[] pubDer) => Hex.Of(SHA256.HashData(pubDer)).Substring(0, 32);

        /// <summary>Is the signature valid for this P-256 public key? Never throws.</summary>
        public static bool Verify(byte[] pubDer, byte[] sig, byte[] msg)
        {
            if (pubDer == null || sig == null || pubDer.Length < 60 || pubDer.Length > 200 || sig.Length < 8 || sig.Length > 80)
                return false;
            try
            {
                using var ec = ECDsa.Create();
                ec.ImportSubjectPublicKeyInfo(pubDer, out int read);
                if (read != pubDer.Length || ec.KeySize != 256) return false;
                return ec.VerifyData(msg, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            }
            catch { return false; }
        }
    }

    /// <summary>This computer's own key (created on first use).</summary>
    static class DeviceIdentity
    {
        static readonly object Lk = new object();
        static ECDsa key;
        static byte[] pub;
        static string id;
        static readonly string FilePath = Path.Combine(AppInfo.AppDir, "identity.json");

        static void Ensure()
        {
            if (key != null) return;
            ECDsa k = null;
            try
            {
                if (File.Exists(FilePath))
                {
                    var o = JsonNode.Parse(File.ReadAllText(FilePath, Encoding.UTF8)) as JsonObject;
                    var priv = Settings.Unprotect(J.Str(o, "key", null));
                    if (priv != null)
                    {
                        var t = ECDsa.Create();
                        t.ImportPkcs8PrivateKey(priv, out _);
                        CryptographicOperations.ZeroMemory(priv);
                        if (t.KeySize == 256) k = t;
                        else t.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("identity.json could not be read (a new key is made): " + ex.Message);
                k = null;
            }
            if (k == null)
            {
                k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                try
                {
                    Directory.CreateDirectory(AppInfo.AppDir);
                    var priv = k.ExportPkcs8PrivateKey();
                    var o = new JsonObject { ["v"] = 1, ["key"] = Settings.Protect(priv) };
                    CryptographicOperations.ZeroMemory(priv);
                    var tmp = FilePath + ".tmp";
                    File.WriteAllText(tmp, o.ToJsonString(), new UTF8Encoding(false));
                    File.Move(tmp, FilePath, overwrite: true);
                }
                catch (Exception ex)
                {
                    Log.Error("identity.json could not be saved: " + ex.Message);   // works for this run only
                }
            }
            key = k;
            pub = k.ExportSubjectPublicKeyInfo();
            id = TrustProto.IdOf(pub);
        }

        public static byte[] Public
        {
            get { lock (Lk) { Ensure(); return pub; } }
        }

        public static string Id
        {
            get { lock (Lk) { Ensure(); return id; } }
        }

        public static byte[] Sign(byte[] msg)
        {
            lock (Lk)
            {
                Ensure();
                return key.SignData(msg, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            }
        }
    }

    sealed class TrustedDevice
    {
        public string Id, Pub, Name, Kind, Ip;
        public double Added, Last;
    }

    /// <summary>The devices this computer trusts (trusted.json). Thread-safe.</summary>
    sealed class TrustStore
    {
        const int MaxEntries = 200;
        readonly string path;
        readonly object lk = new object();
        List<TrustedDevice> items = new List<TrustedDevice>();
        public event Action Changed;

        public static readonly string DefaultPath = Path.Combine(AppInfo.AppDir, "trusted.json");

        public TrustStore(string path)
        {
            this.path = path;
            try
            {
                if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is JsonArray arr)
                    foreach (var n in arr)
                        if (n is JsonObject o)
                        {
                            var d = new TrustedDevice
                            {
                                Id = J.Str(o, "id", ""), Pub = J.Str(o, "pub", ""), Name = J.Str(o, "name", "?"),
                                Kind = J.Str(o, "kind", "pc"), Ip = J.Str(o, "ip", ""), Added = J.Dbl(o, "added", 0), Last = J.Dbl(o, "last", 0),
                            };
                            var pb = Hex.Parse(d.Pub);
                            // an entry whose id doesn't belong to its key is dropped (edited file)
                            if (pb != null && pb.Length > 0 && TrustProto.IdOf(pb) == d.Id) items.Add(d);
                        }
            }
            catch (Exception ex)
            {
                Log.Error("trusted.json could not be read: " + ex.Message);
            }
        }

        static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        public static bool Expired(TrustedDevice d, int days) => days > 0 && Now() - d.Added > days * 86400.0;

        void Save()
        {
            try
            {
                var arr = new JsonArray();
                foreach (var d in items)
                    arr.Add((JsonNode)new JsonObject
                    {
                        ["id"] = d.Id, ["pub"] = d.Pub, ["name"] = d.Name, ["kind"] = d.Kind, ["ip"] = d.Ip,
                        ["added"] = d.Added, ["last"] = d.Last,
                    });
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, arr.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
                                  new UTF8Encoding(false));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Error("trusted.json could not be saved: " + ex.Message);
            }
        }

        void Fire()
        {
            try { Changed?.Invoke(); } catch { }
        }

        public List<TrustedDevice> List()
        {
            lock (lk) return items.Select(d => new TrustedDevice
            {
                Id = d.Id, Pub = d.Pub, Name = d.Name, Kind = d.Kind, Ip = d.Ip, Added = d.Added, Last = d.Last,
            }).ToList();
        }

        public int Count
        {
            get { lock (lk) return items.Count; }
        }

        /// <summary>Trusted = the same id AND the same key, and not expired. An expired entry is removed.</summary>
        public bool IsTrusted(string id, string pubHex, int days)
        {
            bool removed = false, ok = false;
            lock (lk)
            {
                var d = items.FirstOrDefault(x => x.Id == id);
                if (d != null)
                {
                    if (Expired(d, days))
                    {
                        items.Remove(d);
                        Save();
                        removed = true;
                    }
                    else ok = string.Equals(d.Pub, pubHex, StringComparison.OrdinalIgnoreCase);
                }
            }
            if (removed) Fire();
            return ok;
        }

        public void Add(string id, string pubHex, string name, string kind, string ip)
        {
            lock (lk)
            {
                double now = Now();
                items.RemoveAll(x => x.Id == id);
                items.Insert(0, new TrustedDevice
                {
                    Id = id, Pub = pubHex.ToLowerInvariant(), Name = Clip(name), Kind = kind == "phone" ? "phone" : "pc", Ip = ip ?? "",
                    Added = now, Last = now,
                });
                if (items.Count > MaxEntries) items = items.OrderByDescending(x => x.Last).Take(MaxEntries).ToList();
                Save();
            }
            Fire();
        }

        /// <summary>A trusted device connected: remember the time, address and (new) name.</summary>
        public void Touch(string id, string name, string ip)
        {
            lock (lk)
            {
                var d = items.FirstOrDefault(x => x.Id == id);
                if (d == null) return;
                d.Last = Now();
                d.Ip = ip ?? d.Ip;
                if (!string.IsNullOrWhiteSpace(name)) d.Name = Clip(name);
                Save();
            }
            Fire();
        }

        public void Remove(string id)
        {
            lock (lk)
            {
                if (items.RemoveAll(x => x.Id == id) == 0) return;
                Save();
            }
            Fire();
        }

        public void Clear()
        {
            lock (lk)
            {
                items.Clear();
                Save();
            }
            Fire();
        }

        static string Clip(string s)
        {
            s = (s ?? "").Trim();
            if (s.Length == 0) s = "?";
            return s.Length > 64 ? s.Substring(0, 64) : s;
        }
    }

    /// <summary>The host's decision for one incoming connection (used by Host.cs; the same rules as PhoneHost.java).</summary>
    sealed class TrustCheck
    {
        public string DevId;              // null = the client sent no (valid) key
        public string PubHex;
        public bool Valid;                // the signature is right — the client really holds this key
        public bool Trusted;              // valid AND on this computer's list
        public bool TriedTrustOnly;       // signed but sent no password ("I'm trusted") — wrong now → "trust_revoked"
        public bool Requested;            // trust_req: "remember me" from the client's password window
        public string Kind = "pc";

        public static TrustCheck Evaluate(JsonObject req, string nonceHex, string hid, TrustStore store, int days)
        {
            var t = new TrustCheck();
            var pubHex = J.Str(req, "dpub", null);
            var sigHex = J.Str(req, "dsig", null);
            if (string.IsNullOrEmpty(pubHex) || string.IsNullOrEmpty(sigHex)) return t;
            t.TriedTrustOnly = string.IsNullOrEmpty(J.Str(req, "mac", ""));
            t.Requested = J.Bool(req, "trust_req");
            t.Kind = J.Str(req, "dkind", "pc") == "phone" ? "phone" : "pc";
            var pub = Hex.Parse(pubHex);
            var sig = Hex.Parse(sigHex);
            if (pub == null || sig == null || !TrustProto.Verify(pub, sig, TrustProto.Message(nonceHex, hid))) return t;
            t.Valid = true;
            t.PubHex = Hex.Of(pub);
            t.DevId = TrustProto.IdOf(pub);
            t.Trusted = store != null && store.IsTrusted(t.DevId, t.PubHex, days);
            return t;
        }
    }
}
