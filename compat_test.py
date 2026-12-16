"""SamirBeam C# host — compatibility test.
Talks to the host exactly like the Python viewer (app/client_core.py) and the APK do, byte for byte,
and checks every message of protocol v3. Standalone: needs only Python 3 (+ Pillow to decode JPEG patches).

usage: python compat_test.py <host> <port> <password> <inbox-folder> [--expect-frames]
exit code 0 = all checks passed
"""
import hashlib
import hmac
import io
import json
import os
import socket
import ssl
import struct
import sys
import time

# Windows runners print through cp1252: "→", "✓", "ə" would crash every print. Always UTF-8, never crash.
for _s in (sys.stdout, sys.stderr):
    try:
        _s.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

PIN = "c6aac8d75c2312c1ac138349ea4d949cba223b5f3c40b8d6e8f042c24ee52b7d"
ROUNDS = 200_000

HOST, PORT, PASSWORD, INBOX = sys.argv[1], int(sys.argv[2]), sys.argv[3], sys.argv[4]
EXPECT_FRAMES = "--expect-frames" in sys.argv
results = []


def check(name, ok, info=""):
    results.append((name, bool(ok), info))
    print(("PASS " if ok else "FAIL ") + name + (f" — {info}" if info else ""), flush=True)
    if not ok and os.environ.get("GITHUB_ACTIONS"):
        # a GitHub annotation: visible on the run page even without opening the log
        msg = (name + (f" — {info}" if info else "")).replace("%", "%25").replace("\r", "").replace("\n", " ")
        print(f"::error title=compat test::{msg[:900]}", flush=True)
    return ok


class Ch:
    def __init__(self, tls, timeout=15):
        s = socket.create_connection((HOST, PORT), timeout=timeout)
        s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.tls_fp = None
        if tls:
            ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
            ctx.check_hostname = False
            ctx.verify_mode = ssl.CERT_NONE
            ctx.minimum_version = ssl.TLSVersion.TLSv1_2
            s = ctx.wrap_socket(s, server_hostname="SamirRemote")
            der = s.getpeercert(binary_form=True)
            self.tls_fp = hashlib.sha256(der).hexdigest() if der else None
        self.s = s

    def send(self, kind, payload=None):
        if payload is None:
            data = b""
        elif isinstance(payload, (bytes, bytearray)):
            data = bytes(payload)
        elif isinstance(payload, str):
            data = payload.encode("utf-8")
        else:
            data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.s.sendall(struct.pack("!cI", kind, len(data)) + data)

    def _rx(self, n):
        buf = bytearray()
        while len(buf) < n:
            c = self.s.recv(n - len(buf))
            if not c:
                raise ConnectionError("connection lost")
            buf += c
        return bytes(buf)

    def recv(self, timeout=15):
        self.s.settimeout(timeout)
        kind, ln = struct.unpack("!cI", self._rx(5))
        return kind, self._rx(ln) if ln else b""

    def close(self):
        try:
            self.s.close()
        except OSError:
            pass


def jl(b):
    return json.loads(b.decode("utf-8")) if b else {}


def login(tls, password=PASSWORD, name="compat-test", v=3):
    ch = Ch(tls)
    kind, data = ch.recv(10)
    assert kind == b"N", kind
    hello = jl(data)
    mac = ""
    if hello.get("need_pw"):
        key = hashlib.pbkdf2_hmac("sha256", password.encode(), bytes.fromhex(hello["salt"]), ROUNDS)
        mac = hmac.new(key, bytes.fromhex(hello["nonce"]), hashlib.sha256).hexdigest()
    ch.send(b"A", {"mac": mac, "name": name, "v": v, "dec": ["jpeg"]})
    kind, data = ch.recv(20)
    if kind == b"Q":
        kind, data = ch.recv(75)
    return ch, hello, kind, data


# ---------------------------------------------------------------- trusted devices: pure-Python ECDSA P-256
# (no extra packages on the runner). Same wire format as Trust.cs / Trust.java: SPKI DER key, DER signature.
_P = 2**256 - 2**224 + 2**192 + 2**96 - 1
_A = _P - 3
_N = 0xffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551
_G = (0x6b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296,
      0x4fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5)


def _add(p1, p2):
    if p1 is None:
        return p2
    if p2 is None:
        return p1
    if p1[0] == p2[0] and (p1[1] + p2[1]) % _P == 0:
        return None
    if p1 == p2:
        l = (3 * p1[0] * p1[0] + _A) * pow(2 * p1[1], -1, _P) % _P
    else:
        l = (p2[1] - p1[1]) * pow(p2[0] - p1[0], -1, _P) % _P
    x = (l * l - p1[0] - p2[0]) % _P
    return x, (l * (p1[0] - x) - p1[1]) % _P


def _mul(k, pt):
    r = None
    while k:
        if k & 1:
            r = _add(r, pt)
        pt = _add(pt, pt)
        k >>= 1
    return r


class EcKey:
    def __init__(self):
        self.d = int.from_bytes(os.urandom(32), "big") % (_N - 1) + 1
        x, y = _mul(self.d, _G)
        self.spki = bytes.fromhex("3059301306072a8648ce3d020106082a8648ce3d030107034200") + b"\x04" + \
            x.to_bytes(32, "big") + y.to_bytes(32, "big")

    def sign(self, msg):
        z = int.from_bytes(hashlib.sha256(msg).digest(), "big")
        while True:
            k = int.from_bytes(os.urandom(32), "big") % (_N - 1) + 1
            r = _mul(k, _G)[0] % _N
            s = pow(k, -1, _N) * (z + r * self.d) % _N
            if r and s:
                break

        def der_int(v):
            b = v.to_bytes(32, "big").lstrip(b"\x00") or b"\x00"
            if b[0] & 0x80:
                b = b"\x00" + b
            return b"\x02" + bytes([len(b)]) + b
        body = der_int(r) + der_int(s)
        return b"\x30" + bytes([len(body)]) + body


def trust_msg(nonce_hex, hid):
    return ("SamirBeam-trust-v1\n" + nonce_hex.lower() + "\n" + hid).encode("utf-8")


def login_trust(key, password=None, trust_req=False, sign_with=None, bad_nonce=False, tls=True, name="trust-test"):
    """A login that carries the device key. password=None → no password ("I'm trusted")."""
    ch = Ch(tls)
    kind, data = ch.recv(10)
    hello = jl(data)
    mac = ""
    if password is not None and hello.get("need_pw"):
        k = hashlib.pbkdf2_hmac("sha256", password.encode(), bytes.fromhex(hello["salt"]), ROUNDS)
        mac = hmac.new(k, bytes.fromhex(hello["nonce"]), hashlib.sha256).hexdigest()
    nonce = hello.get("nonce", "")
    if bad_nonce:
        nonce = "00" * 32
    sig = (sign_with or key).sign(trust_msg(nonce, hello.get("hid", "")))
    a = {"mac": mac, "name": name, "v": 3, "dec": ["jpeg"], "dpub": key.spki.hex(), "dsig": sig.hex(), "dkind": "phone"}
    if trust_req:
        a["trust_req"] = True
    ch.send(b"A", a)
    kind, data = ch.recv(20)
    if kind == b"Q":
        kind, data = ch.recv(75)
    return ch, hello, kind, jl(data)


def trust_tests():
    k1, k2 = EcKey(), EcKey()

    def step(title, fn):
        try:
            fn()
        except Exception as ex:
            check(title, False, repr(ex))
        time.sleep(0.8)

    def t_hello():
        ch = Ch(False)
        kind, data = ch.recv(10)
        h = jl(data)
        check("trust: N advertises trust + hid", h.get("trust") is True and len(h.get("hid", "")) >= 16, str({k: h.get(k) for k in ("trust", "hid")}))
        ch.close()

    def t_unknown_no_pw():
        ch, _, kind, d = login_trust(k1)
        check("trust: unknown device without password → X trust_revoked", kind == b"X" and d.get("code") == "trust_revoked", str(d))
        ch.close()

    def t_pw_no_req():
        ch, _, kind, d = login_trust(k1, password=PASSWORD)
        check("trust: password login without 'remember' → H trusted=false", kind == b"H" and d.get("trusted") is False, str(d.get("trusted")))
        ch.close()

    def t_add():
        ch, _, kind, d = login_trust(k1, password=PASSWORD, trust_req=True)
        check("trust: password + 'remember this device' → H trusted=true", kind == b"H" and d.get("trusted") is True, str(d.get("trusted")))
        ch.close()

    def t_trusted():
        ch, _, kind, d = login_trust(k1)
        check("trust: trusted device connects WITHOUT password", kind == b"H" and d.get("trusted") is True, kind.decode() + " " + str(d)[:200])
        ch.close()

    def t_other_key():
        ch, _, kind, d = login_trust(k2)
        check("trust: another key is not trusted → trust_revoked", kind == b"X" and d.get("code") == "trust_revoked", str(d))
        ch.close()

    def t_forged():
        ch, _, kind, d = login_trust(k1, sign_with=k2)
        check("trust: trusted key + wrong signature → rejected", kind == b"X" and d.get("code") == "trust_revoked", str(d))
        ch.close()

    def t_replay():
        ch, _, kind, d = login_trust(k1, bad_nonce=True)
        check("trust: signature for another nonce (replay) → rejected", kind == b"X" and d.get("code") == "trust_revoked", str(d))
        ch.close()

    def t_bad_pw_with_key():
        ch, _, kind, d = login_trust(k2, password="wrong-password", trust_req=True)
        check("trust: wrong password + 'remember' → bad_pw, not trusted", kind == b"X" and d.get("code") == "bad_pw", str(d))
        ch.close()

    def t_still_untrusted():
        ch, _, kind, d = login_trust(k2)
        check("trust: after a wrong password the device is still NOT trusted", kind == b"X" and d.get("code") == "trust_revoked", str(d))
        ch.close()

    for title, fn in (("trust hello", t_hello), ("trust unknown", t_unknown_no_pw), ("trust pw", t_pw_no_req),
                      ("trust add", t_add), ("trust login", t_trusted), ("trust other key", t_other_key),
                      ("trust forged", t_forged), ("trust replay", t_replay), ("trust bad pw", t_bad_pw_with_key),
                      ("trust still untrusted", t_still_untrusted)):
        step(title, fn)


def main():
    # 1) hello + status probe (plain, like the APK's online check)
    try:
        ch = Ch(False)
        kind, data = ch.recv(10)
        hello = jl(data)
        check("plain hello N", kind == b"N" and hello.get("v") == 3 and len(bytes.fromhex(hello["nonce"])) == 32,
              str({k: hello.get(k) for k in ("v", "need_pw", "ask", "name")}))
        ch.send(b"P")
        kind, data = ch.recv(10)
        p = jl(data)
        check("probe P → p", kind == b"p" and "busy" in p and p.get("busy") is False and p.get("name"), str(p))
        ch.close()
    except Exception as ex:
        check("plain hello / probe", False, repr(ex))

    # 2) TLS: the pinned certificate + login
    try:
        ch, hello, kind, data = login(True)
        check("TLS certificate pin", ch.tls_fp == PIN, ch.tls_fp or "none")
        info = jl(data)
        ok = kind == b"H" and isinstance(info.get("monitors"), list) and info["w"] > 0 and info["h"] > 0 and "monitor" in info
        check("TLS login → H (screen info)", ok, str(info))
        if kind != b"H":
            ch.close()
            ch = None
    except Exception as ex:
        check("TLS login", False, repr(ex))
        ch = None

    # 3) the stream: S every second, F frames (decode every JPEG patch), acks, settings, input
    if ch:
        frames, stats, bad = 0, [], []
        ch.send(b"E", {"t": "cfg", "preset": "auto"})
        ch.send(b"E", {"t": "cfg", "view": [800, 600]})
        ch.send(b"E", {"t": "move", "x": 0.5, "y": 0.5})
        ch.send(b"E", {"t": "ping"})
        ch.send(b"C", "SamirBeam clipboard test ✓ əğış")
        t0 = time.time()
        # frames already on the way before the host read the "view" setting may still be full size
        view_from = t0 + 1.5
        try:
            from PIL import Image
        except ImportError:
            Image = None
        while time.time() - t0 < 8:
            try:
                kind, data = ch.recv(5)
            except socket.timeout:
                continue
            if kind == b"S":
                stats.append(jl(data))
            elif kind == b"F":
                seq, fw, fh, n = struct.unpack_from("!IHHH", data)
                off = 10
                for _ in range(n):
                    x, y, ln = struct.unpack_from("!HHI", data, off)
                    off += 8
                    jpg = data[off:off + ln]
                    off += ln
                    if not jpg.startswith(b"\xff\xd8"):
                        bad.append("not a JPEG")
                    elif Image is not None:
                        im = Image.open(io.BytesIO(jpg))
                        im.load()
                        if x + im.size[0] > fw or y + im.size[1] > fh:
                            bad.append(f"patch out of frame {x},{y} {im.size} > {fw}x{fh}")
                if off != len(data):
                    bad.append(f"frame length mismatch {off} != {len(data)}")
                if (fw > 800 or fh > 600) and time.time() > view_from:
                    bad.append(f"view limit ignored: {fw}x{fh}")
                frames += 1
                ch.send(b"a", struct.pack("!I", seq))
            elif kind == b"R":
                pass
        ch.send(b"E", {"t": "ping"})
        keys = {"rtt", "fps", "kbps", "lvl", "lvls", "cap", "enc", "cap_err", "fg_admin"}
        check("heartbeat S every second", len(stats) >= 5 and all(keys <= set(s) for s in stats),
              f"{len(stats)} stats, last={stats[-1] if stats else None}")
        cap_err = stats[-1].get("cap_err") if stats else None
        if EXPECT_FRAMES:
            check("frames F (valid JPEG patches)", frames >= 3 and not bad, f"{frames} frames, problems={bad[:3]}, cap_err={cap_err}")
        else:
            check("frames F are valid (none required on a headless runner)", not bad,
                  f"{frames} frames, cap_err={cap_err}")

        # 4) files: root list, upload, download
        try:
            ch.send(b"L", {"req": 7, "path": ""})
            kind, data = ch.recv(10)
            while kind in (b"S", b"F", b"R"):
                kind, data = ch.recv(10)
            l = jl(data)
            check("file list root (L → l)", kind == b"l" and l.get("req") == 7 and any(e.get("d") for e in l.get("entries", [])),
                  f"{len(l.get('entries', []))} entries")
            content = os.urandom(300_000) + "son ✓".encode()
            ch.send(b"U", {"fid": 1, "rel": "compat/hello ✓.bin", "size": len(content)})
            for i in range(0, len(content), 192 * 1024):
                ch.send(b"u", struct.pack("!I", 1) + content[i:i + 192 * 1024])
            ch.send(b"V", {"fid": 1})
            ch.send(b"B", {"batch": "b1"})
            while True:
                kind, data = ch.recv(10)
                if kind == b"Y":
                    break
            y = jl(data)
            saved = os.path.join(INBOX, "compat", "hello ✓.bin")
            same = os.path.isfile(saved) and open(saved, "rb").read() == content
            check("upload U/u/V/B → Y + file on disk", y.get("ok") and y.get("count") == 1 and y.get("batch") == "b1" and same,
                  str({k: y.get(k) for k in ("ok", "count", "errors")}))
            ch.send(b"G", {"req": 9, "paths": [saved]})
            got, total, done = bytearray(), None, None
            while done is None:
                kind, data = ch.recv(10)
                if kind == b"T":
                    total = jl(data)
                elif kind == b"d":
                    got += data[4:]
                elif kind == b"Z":
                    done = jl(data)
            check("download G → T/D/d/W/Z", done.get("ok") and done.get("count") == 1 and bytes(got) == content
                  and total and total.get("total") == len(content), str(done))
        except Exception as ex:
            check("files", False, repr(ex))

        # 5) the same device reconnects → the old session is replaced (no "busy")
        try:
            ch2, _, kind, data = login(True)
            check("reconnect from the same address replaces the old session", kind == b"H", kind.decode())
            try:
                ch.s.settimeout(5)
                dead = False
                t1 = time.time()
                while time.time() - t1 < 5:
                    if not ch.s.recv(65536):
                        dead = True
                        break
            except (OSError, ConnectionError):
                dead = True
            check("old session closed", dead)
            ch2.close()
        except Exception as ex:
            check("reconnect", False, repr(ex))
        time.sleep(1.0)

    # 6) plain (no TLS) login works too
    try:
        ch, _, kind, _ = login(False)
        check("plain login → H", kind == b"H", kind.decode())
        ch.close()
        time.sleep(1.0)
    except Exception as ex:
        check("plain login", False, repr(ex))

    # 7) trusted devices (Trust.cs) — before the wrong-password checks
    if "--no-trust" not in sys.argv:
        trust_tests()

    # 8) wrong password / old client
    try:
        ch, _, kind, data = login(True, password="wrong-password")
        check("wrong password → X bad_pw", kind == b"X" and jl(data).get("code") == "bad_pw", data.decode("utf-8", "replace"))
        ch.close()
    except Exception as ex:
        check("wrong password", False, repr(ex))
    try:
        ch, _, kind, data = login(True, v=2)
        check("old client (v2) → X old_client", kind == b"X" and jl(data).get("code") == "old_client", data.decode("utf-8", "replace"))
        ch.close()
    except Exception as ex:
        check("old client", False, repr(ex))

    failed = [r for r in results if not r[1]]
    print(f"\n{len(results) - len(failed)}/{len(results)} checks passed", flush=True)
    return 1 if failed else 0


if __name__ == "__main__":
    try:
        rc = main()
    except Exception as ex:                      # never hide a crash of the test itself
        import traceback
        traceback.print_exc()
        check("test finished without crashing", False, repr(ex))
        rc = 1
    sys.exit(rc)
