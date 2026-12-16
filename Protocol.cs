// Wire protocol v3: [1 byte kind][uint32 big-endian length][payload]; JSON payloads are UTF-8.
// Password: PBKDF2-HMAC-SHA256 (200 000 rounds) + HMAC-SHA256 over a random nonce.
// TLS: the same embedded self-signed certificate as the Python version and the APK (clients pin its fingerprint).
using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace SamirBeam
{
    sealed class ProtocolException : Exception
    {
        public ProtocolException(string m) : base(m) { }
    }

    /// <summary>One connection. Any number of threads may Send at the same time; one thread reads.</summary>
    sealed class BeamChannel : IDisposable
    {
        readonly Socket sock;
        readonly Stream stream;
        readonly int maxMsg;
        readonly object wlock = new object();
        readonly byte[] hdrIn = new byte[5];
        long lastRxTicks;
        int closed;

        public bool IsTls { get; }
        public bool Closed => Volatile.Read(ref closed) != 0;

        public BeamChannel(Socket sock, Stream stream, int maxMsg, bool tls)
        {
            this.sock = sock;
            this.stream = stream;
            this.maxMsg = maxMsg;
            IsTls = tls;
            Touch();
            try { sock.NoDelay = true; } catch { }
        }

        void Touch() => Interlocked.Exchange(ref lastRxTicks, System.Diagnostics.Stopwatch.GetTimestamp());

        /// <summary>Seconds since the last received byte.</summary>
        public double Idle =>
            (System.Diagnostics.Stopwatch.GetTimestamp() - Interlocked.Read(ref lastRxTicks)) / (double)System.Diagnostics.Stopwatch.Frequency;

        /// <summary>Read timeout in milliseconds; 0 or less = infinite.</summary>
        public void SetReadTimeout(int ms)
        {
            try { sock.ReceiveTimeout = ms > 0 ? ms : 0; } catch { }
        }

        public void Send(char kind) => Send(kind, Array.Empty<byte>());
        public void Send(char kind, JsonNode payload) => Send(kind, J.Bytes(payload));
        public void Send(char kind, string text) => Send(kind, Encoding.UTF8.GetBytes(text ?? ""));

        public void Send(char kind, byte[] data)
        {
            data ??= Array.Empty<byte>();
            lock (wlock)
            {
                if (Closed) throw new IOException("connection is closed");
                if (data.Length < 65536)
                {
                    var buf = new byte[5 + data.Length];
                    buf[0] = (byte)kind;
                    BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(1), (uint)data.Length);
                    Buffer.BlockCopy(data, 0, buf, 5, data.Length);
                    stream.Write(buf, 0, buf.Length);
                }
                else
                {
                    var hdr = new byte[5];
                    hdr[0] = (byte)kind;
                    BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(1), (uint)data.Length);
                    stream.Write(hdr, 0, 5);
                    stream.Write(data, 0, data.Length);
                }
                stream.Flush();
            }
        }

        void ReadExact(byte[] buf, int n)
        {
            int off = 0;
            while (off < n)
            {
                int got = stream.Read(buf, off, Math.Min(n - off, 1 << 20));
                if (got <= 0) throw new IOException("connection lost");
                off += got;
                Touch();            // a big frame on a weak line takes seconds — that's not "dead"
            }
        }

        public (char Kind, byte[] Data) Recv()
        {
            ReadExact(hdrIn, 5);
            char kind = (char)hdrIn[0];
            uint len = BinaryPrimitives.ReadUInt32BigEndian(hdrIn.AsSpan(1));
            if (len > (uint)maxMsg) throw new ProtocolException("message too large");
            var data = new byte[len];
            if (len > 0) ReadExact(data, (int)len);
            Touch();
            return (kind, data);
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            try { sock.Shutdown(SocketShutdown.Both); } catch { }     // wakes a blocked Read/Write
            try { stream.Dispose(); } catch { }
            try { sock.Dispose(); } catch { }
        }

        public void Dispose() => Close();
    }

    static class Auth
    {
        public static byte[] DeriveKey(string password, byte[] salt) =>
            Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password ?? ""), salt ?? Array.Empty<byte>(),
                                      AppInfo.Pbkdf2Rounds, HashAlgorithmName.SHA256, 32);

        public static string Mac(byte[] key, byte[] nonce) => Hex.Of(HMACSHA256.HashData(key, nonce));

        /// <summary>Constant-time comparison (Python: hmac.compare_digest).</summary>
        public static bool CheckMac(byte[] key, byte[] nonce, string macHex)
        {
            try
            {
                var a = Encoding.ASCII.GetBytes(Mac(key, nonce));
                var b = Encoding.UTF8.GetBytes(macHex ?? "");
                return CryptographicOperations.FixedTimeEquals(a, b);
            }
            catch { return false; }
        }
    }

    static class Tls
    {
        public const byte TlsHello = 0x16;   // first byte of a TLS ClientHello record
        public const string PinSha256 = "c6aac8d75c2312c1ac138349ea4d949cba223b5f3c40b8d6e8f042c24ee52b7d";

        const string CertPem = @"-----BEGIN CERTIFICATE-----
MIIBoDCCAUegAwIBAgIUKkLmbm+Wvc0RoN2zkdeHEQ/m+AQwCgYIKoZIzj0EAwIw
FjEUMBIGA1UEAwwLU2FtaXJSZW1vdGUwIBcNMjYxMjAxMDEwNzQzWhgPMjEyNjEx
MDcwMTA3NDNaMBYxFDASBgNVBAMMC1NhbWlyUmVtb3RlMFkwEwYHKoZIzj0CAQYI
KoZIzj0DAQcDQgAEbNhqAkmWrCY76gO3wvSXQMaMWYenIG3Euhxb5XFSw5I3Tmca
GKQP+eCLUpRp6eLnmbbKOOKi/FCedslvpAwxSaNxMG8wHQYDVR0OBBYEFP+6ac1G
f//5J1xuK/AfKA8eU8IaMB8GA1UdIwQYMBaAFP+6ac1Gf//5J1xuK/AfKA8eU8Ia
MA8GA1UdEwEB/wQFMAMBAf8wHAYDVR0RBBUwE4ILU2FtaXJSZW1vdGWHBH8AAAEw
CgYIKoZIzj0EAwIDRwAwRAIgGBxHx1YYwfrTpTWJiZDhgGqwmLI7suirP3AbvuLN
gg4CIBgmb1fqmE1UbDkIwWt3epr0x0U6pPck5eRquEoiFhna
-----END CERTIFICATE-----";

        const string KeyPem = @"-----BEGIN PRIVATE KEY-----
MIGHAgEAMBMGByqGSM49AgEGCCqGSM49AwEHBG0wawIBAQQgdmcrq49dsg4ZDTyr
T3jtPVbbzutKxop09DlTbUU9JoqhRANCAARs2GoCSZasJjvqA7fC9JdAxoxZh6cg
bcS6HFvlcVLDkjdOZxoYpA/54ItSlGnp4ueZtso44qL8UJ52yW+kDDFJ
-----END PRIVATE KEY-----";

        static X509Certificate2 serverCert;
        static readonly object Lk = new object();

        /// <summary>The certificate with its private key, usable by Windows SChannel
        /// (a key straight from PEM is "ephemeral" and SChannel refuses it — so it goes through PKCS#12).</summary>
        public static X509Certificate2 ServerCert
        {
            get
            {
                lock (Lk)
                {
                    if (serverCert == null)
                    {
                        using var tmp = X509Certificate2.CreateFromPem(CertPem, KeyPem);
                        serverCert = new X509Certificate2(tmp.Export(X509ContentType.Pkcs12),
                                                          (string)null, X509KeyStorageFlags.UserKeySet);
                    }
                    return serverCert;
                }
            }
        }

        public static string Fingerprint(X509Certificate c) =>
            c == null ? null : Hex.Of(SHA256.HashData(c.GetRawCertData()));

        public static SslStream WrapServer(Socket s)
        {
            var ns = new NetworkStream(s, ownsSocket: false);
            var ssl = new SslStream(ns, leaveInnerStreamOpen: false);
            int old = s.ReceiveTimeout;
            s.ReceiveTimeout = 15000;          // a stuck handshake must not hold the thread forever
            try
            {
                ssl.AuthenticateAsServer(ServerCert, false, SslProtocols.None, false);
            }
            catch
            {
                ssl.Dispose();
                throw;
            }
            s.ReceiveTimeout = old;
            return ssl;
        }

        /// <summary>Client side (the viewer). The certificate must be ours (pinned fingerprint).
        /// timeout — seconds for the whole handshake (a silent host must not hang the connect).</summary>
        public static SslStream WrapClient(Socket s, double timeout = 10)
        {
            var ns = new NetworkStream(s, ownsSocket: false);
            var ssl = new SslStream(ns, false, (sender, cert, chain, errors) => Fingerprint(cert) == PinSha256);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, timeout)));
            try
            {
                ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "SamirRemote",
                    EnabledSslProtocols = SslProtocols.None,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                }, cts.Token).GetAwaiter().GetResult();
            }
            catch
            {
                ssl.Dispose();
                throw;
            }
            return ssl;
        }
    }
}
