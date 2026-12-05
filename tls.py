"""TLS transport layer — SamirBeam.
The same self-signed certificate is embedded on both sides. The client pins the fingerprint.
Note: the key ships with the program — it fully protects against passive eavesdropping; against active MITM
it protects together with the existing password-HMAC layer + Tailscale (WireGuard).
"""
import ssl, socket, hashlib, tempfile, os, atexit

TLS_HELLO = 0x16                 # TLS handshake record ContentType — first byte
PIN_SHA256 = "c6aac8d75c2312c1ac138349ea4d949cba223b5f3c40b8d6e8f042c24ee52b7d"

_CERT_PEM = """-----BEGIN CERTIFICATE-----
MIIBoDCCAUegAwIBAgIUKkLmbm+Wvc0RoN2zkdeHEQ/m+AQwCgYIKoZIzj0EAwIw
FjEUMBIGA1UEAwwLU2FtaXJSZW1vdGUwIBcNMjYxMjAxMDEwNzQzWhgPMjEyNjEx
MDcwMTA3NDNaMBYxFDASBgNVBAMMC1NhbWlyUmVtb3RlMFkwEwYHKoZIzj0CAQYI
KoZIzj0DAQcDQgAEbNhqAkmWrCY76gO3wvSXQMaMWYenIG3Euhxb5XFSw5I3Tmca
GKQP+eCLUpRp6eLnmbbKOOKi/FCedslvpAwxSaNxMG8wHQYDVR0OBBYEFP+6ac1G
f//5J1xuK/AfKA8eU8IaMB8GA1UdIwQYMBaAFP+6ac1Gf//5J1xuK/AfKA8eU8Ia
MA8GA1UdEwEB/wQFMAMBAf8wHAYDVR0RBBUwE4ILU2FtaXJSZW1vdGWHBH8AAAEw
CgYIKoZIzj0EAwIDRwAwRAIgGBxHx1YYwfrTpTWJiZDhgGqwmLI7suirP3AbvuLN
gg4CIBgmb1fqmE1UbDkIwWt3epr0x0U6pPck5eRquEoiFhna
-----END CERTIFICATE-----"""
_KEY_PEM = """-----BEGIN PRIVATE KEY-----
MIGHAgEAMBMGByqGSM49AgEGCCqGSM49AwEHBG0wawIBAQQgdmcrq49dsg4ZDTyr
T3jtPVbbzutKxop09DlTbUU9JoqhRANCAARs2GoCSZasJjvqA7fC9JdAxoxZh6cg
bcS6HFvlcVLDkjdOZxoYpA/54ItSlGnp4ueZtso44qL8UJ52yW+kDDFJ
-----END PRIVATE KEY-----"""

_paths = None
def _files():
    global _paths
    if _paths is None:
        d = tempfile.mkdtemp(prefix="srtls_")
        cp = os.path.join(d, "c.pem"); kp = os.path.join(d, "k.pem")
        with open(cp, "w") as f: f.write(_CERT_PEM)
        with open(kp, "w") as f: f.write(_KEY_PEM)
        try: os.chmod(kp, 0o600)
        except Exception: pass
        _paths = (cp, kp)
        def _clean():
            for p in _paths:
                try: os.remove(p)
                except Exception: pass
            try: os.rmdir(d)
            except Exception: pass
        atexit.register(_clean)
    return _paths

def server_context():
    cp, kp = _files()
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.load_cert_chain(cp, kp)
    ctx.minimum_version = ssl.TLSVersion.TLSv1_2
    return ctx

def client_context():
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE          # we check the fingerprint manually
    ctx.minimum_version = ssl.TLSVersion.TLSv1_2
    return ctx

def peer_fp(ss):
    der = ss.getpeercert(binary_form=True)
    return hashlib.sha256(der).hexdigest() if der else None

def wrap_client(sock):
    ss = client_context().wrap_socket(sock, server_hostname="SamirRemote")
    fp = peer_fp(ss)
    if fp != PIN_SHA256:
        try: ss.close()
        except Exception: pass
        raise ssl.SSLError("TLS fingerprint mismatch (MITM?) got=%s" % fp)
    return ss

def wrap_server(sock):
    return server_context().wrap_socket(sock, server_side=True)
