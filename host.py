"""Server side: accepts connections to this computer.
Screen capture and mouse/keyboard objects are injected from outside (so it can be tested)."""
import os
import socket
import ssl
import threading
import time

from .common import (CHUNK, DEFAULT_PRESET, MODE_ASK, MODE_BOTH, MODE_PASSWORD, PRESETS,
                     PROTO_VERSION, SERVER_MAX_MSG, Channel, check_mac, jload, log_error, pack_chunk,
                     safe_join, set_keepalive, tr, unique_path, unpack_chunk, walk_paths)
from .frames import ACK, AUTO_LEVELS, AutoQuality, FlowWindow, FrameEncoder, RateMeter, pack_frame

MAX_LIST = 5000
FAIL_LIMIT = 5
FAIL_WINDOW = 300
# Wire token for a cancelled transfer (clients compare against it) — kept as-is for compatibility.
CANCELLED_ERR = "ləğv edildi"
PING_TIMEOUT = 20.0       # if nothing arrives from a heartbeat-sending client for this long — it's dead
CAPTURE_RETRY = 0.5       # when screen capture fails (lock screen, UAC, monitor changed), retry after this many seconds


_IS_ADMIN = None


def _fg_admin():
    """5.1: an admin window is in the foreground and we aren't admin → control is blocked by Windows."""
    global _IS_ADMIN
    try:
        from . import winutil
        if _IS_ADMIN is None:
            _IS_ADMIN = winutil.is_admin()
        return (not _IS_ADMIN) and winutil.foreground_is_admin_window()
    except Exception:
        return False


class HostCallbacks:
    """The UI overrides these methods. All are called from network threads."""

    def session_started(self, name, ip): pass
    def session_ended(self, name): pass
    def ask_approval(self, name, ip): return False
    def clipboard(self, text): pass
    def files_received(self, folder, count, errors): pass
    def log(self, msg): pass


class HostServer:
    def __init__(self, get_settings, callbacks, capture_factory, input_factory, port, bind="0.0.0.0"):
        """get_settings() -> {"mode", "salt": bytes|None, "key": bytes|None, "name", "inbox"}"""
        self.get_settings = get_settings
        self.cb = callbacks
        self.capture_factory = capture_factory
        self.input_factory = input_factory
        self.port = port
        self.bind = bind
        self.sock = None
        self.running = False
        self.session = None
        self.session_lock = threading.Lock()
        self.fails = {}
        self.fails_lock = threading.Lock()

    # ------------------------------------------------ start / stop
    def start(self):
        s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):       # Windows: don't let someone else steal the port
            s.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        else:
            s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        s.bind((self.bind, self.port))
        s.listen(8)
        self.sock = s
        self.running = True
        threading.Thread(target=self._accept_loop, daemon=True, name="host-accept").start()

    def stop(self):
        self.running = False
        if self.sock:
            try:
                self.sock.shutdown(socket.SHUT_RDWR)   # wakes a pending accept(), the port is freed immediately
            except OSError:
                pass
            try:
                self.sock.close()
            except OSError:
                pass
            self.sock = None
        self.kick(notify=False)          # the program is closing/restarting — let the client come back by itself

    def kick(self, notify=True):
        """notify=True: the client is told "ended on purpose" (5.2) — it doesn't auto-reconnect."""
        s = self.session
        if s:
            s.kicked = notify
            if notify:
                def tell():
                    try:
                        s.ch.send(b"X", {"code": "kicked", "msg": tr("Qarşı tərəf bağlantını kəsdi.", "The other side ended the connection.")})
                    except Exception:
                        pass
                t = threading.Thread(target=tell, daemon=True, name="kick")
                t.start()
                t.join(1.5)                  # if the network is frozen don't hold up the UI — close after 1.5 s anyway
            s.ch.close()

    def _evict_stale(self, ip):
        """If a reconnect comes from the same address, the old session is almost always dead
        (the network dropped and the client is reconnecting). Evict it so a "busy" error doesn't appear.
        The phone app (APK) does the same."""
        s = self.session
        if s is None or s.ip != ip:
            return
        self.cb.log(f"Closing the old session (reconnect): {s.name} ({ip})")
        s.evicted = True
        s.alive = False
        s.ch.close()
        for _ in range(60):                      # wait ~1.5 s for it to clean up
            if self.session is not s:
                return
            time.sleep(0.025)
        with self.session_lock:                  # still stuck — force release
            if self.session is s:
                self.session = None

    def push_clipboard(self, text):
        s = self.session
        if s and s.alive:
            try:
                s.ch.send(b"C", text)
            except Exception:
                pass

    @property
    def active_name(self):
        s = self.session
        return s.name if s else None

    # ------------------------------------------------ against password guessing
    def _note_fail(self, ip):
        with self.fails_lock:
            self.fails.setdefault(ip, []).append(time.time())

    def _blocked(self, ip):
        now = time.time()
        with self.fails_lock:
            lst = [t for t in self.fails.get(ip, []) if now - t < FAIL_WINDOW]
            self.fails[ip] = lst
            return len(lst) >= FAIL_LIMIT

    # ------------------------------------------------ accept
    def _accept_loop(self):
        while self.running:
            try:
                conn, addr = self.sock.accept()
            except OSError:
                break
            threading.Thread(target=self._handle, args=(conn, addr), daemon=True,
                             name="host-conn").start()

    def _plain_probe_only(self, conn):
        """Plain connection when TLS is required: only answer the "P" (online/busy) query, reject the rest."""
        ch = Channel(conn, 65536)
        try:
            ch.settimeout(10)
            st = self.get_settings()
            ch.send(b"N", {"v": PROTO_VERSION, "nonce": os.urandom(32).hex(), "salt": "",
                           "need_pw": False, "ask": False, "name": st.get("name", ""), "tls_required": True})
            kind, _data = ch.recv()
            if kind == b"P":
                ch.send(b"p", {"name": st.get("name", ""), "busy": self.session is not None})
            else:
                ch.send(b"X", {"code": "tls_required",
                               "msg": tr("Bu kompüter yalnız şifrəli (TLS) qoşulma qəbul edir. Proqramını yenilə.", "This computer only accepts encrypted (TLS) connections. Update your app.")})
        except Exception:
            pass
        finally:
            ch.close()

    def _handle(self, conn, addr):
        ip = addr[0]
        set_keepalive(conn)              # detect a dead client within ~20 s (so the session doesn't stay stuck "busy")
        # --- opportunistic TLS: check the first byte (0x16 => TLS ClientHello) ---
        try:
            from . import tls as _tls
            conn.settimeout(3.0)          # on relay (DERP) latency the TLS hello may arrive late — don't rush
            try:
                first = conn.recv(1, socket.MSG_PEEK)
            except (socket.timeout, TimeoutError):
                first = b""
            conn.settimeout(None)
            want_tls = first[:1] == bytes([_tls.TLS_HELLO])
            if want_tls:
                conn = _tls.wrap_server(conn)
            elif self.get_settings().get("tls_required"):
                # The phone (APK) does its status check unencrypted — answer it, but reject the connection.
                self._plain_probe_only(conn)
                return
        except Exception:
            try: conn.close()
            except Exception: pass
            return
        ch = Channel(conn, SERVER_MAX_MSG)
        try:
            ch.settimeout(120)
            st = self.get_settings()
            mode = st.get("mode", MODE_PASSWORD)
            need_pw = mode in (MODE_PASSWORD, MODE_BOTH)
            ask = mode in (MODE_ASK, MODE_BOTH)
            nonce = os.urandom(32)
            salt = st.get("salt") or b""
            ch.send(b"N", {"v": PROTO_VERSION, "nonce": nonce.hex(), "salt": salt.hex(),
                           "need_pw": need_pw, "ask": ask, "name": st.get("name", "")})
            kind, data = ch.recv()
            if kind == b"P":                      # live status check
                ch.send(b"p", {"name": st.get("name", ""), "busy": self.session is not None})
                return
            if kind != b"A":
                return
            req = jload(data)
            client_name = str(req.get("name") or ip)[:64]
            if req.get("v", 2) < PROTO_VERSION:
                ch.send(b"X", {"code": "old_client", "msg": tr("Sənin SamirBeam-un köhnədir — qarşıda yeni versiya var. Öz proqramını da yenilə.",
                                                               "Your SamirBeam is outdated — the other side has a newer version. Update yours too.")})
                return
            if self._blocked(ip):
                ch.send(b"X", {"code": "blocked", "msg": tr("Çox səhv cəhd edildi. 5 dəqiqə sonra yenidən yoxla.", "Too many wrong attempts. Try again in 5 minutes.")})
                return
            if need_pw:
                key = st.get("key")
                if not key:
                    ch.send(b"X", {"code": "no_pw", "msg": tr("Bu kompüterdə hələ şifrə təyin edilməyib.", "No password has been set on this computer yet.")})
                    return
                if not check_mac(key, nonce, req.get("mac", "")):
                    self._note_fail(ip)
                    self.cb.log(f"Wrong password: {client_name} ({ip})")
                    time.sleep(1.5)
                    ch.send(b"X", {"code": "bad_pw", "msg": tr("Şifrə səhvdir.", "Wrong password.")})
                    return
            self._evict_stale(ip)
            if self.session is not None:
                ch.send(b"X", {"code": "busy", "msg": tr("Bu kompüter hazırda başqa bağlantıdadır.", "This computer is busy with another connection.")})
                return
            if ask:
                ch.send(b"Q", {})
                if not self.cb.ask_approval(client_name, ip):
                    self.cb.log(f"Rejected: {client_name} ({ip})")
                    ch.send(b"X", {"code": "rejected", "msg": tr("Qarşı tərəf qoşulmanı rədd etdi.", "The other side declined the connection.")})
                    return
            with self.session_lock:
                if self.session is not None:
                    ch.send(b"X", {"code": "busy", "msg": tr("Bu kompüter hazırda başqa bağlantıdadır.", "This computer is busy with another connection.")})
                    return
                if self.session is not None and self.session.ip == ip:   # if the old one came back while waiting for approval
                    self.session.ch.close()
                    self.session = None
                if self.session is not None:
                    ch.send(b"X", {"code": "busy", "msg": tr("Bu kompüter hazırda başqa bağlantıdadır.", "This computer is busy with another connection.")})
                    return
                sess = Session(self, ch, client_name, ip, st.get("inbox"))
                self.session = sess
            ch.settimeout(None)
            sess.run()
        except Exception:
            pass
        finally:
            ch.close()


class Session:
    def __init__(self, server, ch, name, ip, inbox):
        self.srv = server
        self.ch = ch
        self.name = name
        self.ip = ip
        self.inbox = inbox or os.path.join(os.path.expanduser("~"), "SamirRemote faylları")
        self.alive = True
        self.preset = DEFAULT_PRESET
        self.cfg = dict(PRESETS.get(DEFAULT_PRESET) or PRESETS["high"])
        self.auto = AutoQuality()
        self.view = None
        self.seq = 0
        self.flow = FlowWindow()
        self.flow_lock = threading.Lock()
        self.fps_meter = RateMeter()
        self.byte_meter = RateMeter()
        self.cap_ms = 0.0
        self.enc_ms = 0.0
        self.cap_err = 0          # consecutive screen capture errors
        self.ping_seen = False    # does the client send heartbeats (5.0+)
        self.bad_events = 0
        self.end_reason = None
        self.evicted = False
        self.started_at = time.time()
        self.monitors = []
        self.mon_index = 1
        self.force = False
        self.input = None
        self.uploads = {}         # fid -> dict
        self.batch_count = 0
        self.batch_errors = []
        self.cancelled = set()    # cancelled downloads
        self.fid_counter = 0
        self.fid_lock = threading.Lock()

    # ------------------------------------------------ main loop
    def run(self):
        self.srv.cb.session_started(self.name, self.ip)
        self.srv.cb.log(f"Connected: {self.name} ({self.ip})")
        try:
            self.input = self.srv.input_factory()
            with self.srv.capture_factory() as cap:
                self.monitors = cap.monitors()
            if len(self.monitors) < 2:
                self.mon_index = 0
            self.ch.send(b"H", self._screen_info())
            threading.Thread(target=self._stream, daemon=True, name="host-stream").start()
            threading.Thread(target=self._heartbeat, daemon=True, name="host-heartbeat").start()   # 6.2
            while True:
                kind, data = self.ch.recv()
                self._dispatch(kind, data)
        except Exception as ex:
            self.end_reason = ex
        finally:
            self.alive = False
            self._log_end()
            if self.input:
                try:
                    self.input.release_all()
                except Exception:
                    pass
            self._abort_uploads()
            with self.srv.session_lock:
                if self.srv.session is self:
                    self.srv.session = None
            self.srv.cb.log(f"Disconnected: {self.name}")
            if self.srv.session is None:        # 5.2: if a new session has already started, don't show it as "ended"
                self.srv.cb.session_ended(self.name)

    def _log_end(self):
        """5.1: why the session ended — to error.log (to investigate frequent drops)."""
        ex = self.end_reason
        if self.evicted:
            why = "the same device reconnected — old session closed"
        elif getattr(self, "kicked", False):
            why = "\"Disconnect\" was pressed on this computer"
        elif getattr(self, "idle_timeout", False) or isinstance(ex, (socket.timeout, TimeoutError)):
            why = "client sent nothing for 20 s (network froze or the client shut down)"
        elif ex is None or (isinstance(ex, ConnectionError) and "connection lost" in str(ex)):
            why = "the client closed the connection"
        elif isinstance(ex, (ConnectionResetError, ConnectionAbortedError, BrokenPipeError)):
            why = "connection dropped suddenly (Wi-Fi/mobile changed, router or client went away)"
        else:
            why = repr(ex)
        dur = time.time() - self.started_at
        log_error(f"Session ended: {self.name} ({self.ip}), lasted {dur:.0f} s — {why}")

    def _screen_info(self):
        mons = [{"w": m["width"], "h": m["height"]} for m in self.monitors]
        cur = self.monitors[self.mon_index]
        return {"monitors": mons, "monitor": self.mon_index,
                "w": cur["width"], "h": cur["height"], "name": self.srv.get_settings().get("name", "")}

    def _dispatch(self, kind, data):
        try:
            self._dispatch_inner(kind, data)
        except (ConnectionError, ssl.SSLError, socket.timeout):
            raise                                  # network error — the session ends
        except OSError as ex:
            # 6.2: the mouse/keyboard/window API (WinError) or a file error can be an OSError —
            # that used to close the WHOLE session. If the channel really broke, the next recv will notice anyway.
            if self.ch.closed:
                raise
            self.bad_events += 1
            if self.bad_events <= 5:
                log_error(f"{self.name}: event OS error ({kind!r}): {ex!r}")
        except Exception as ex:
            # 5.1: one unusual event (e.g. a mouse/keyboard error) must not kill the whole session
            self.bad_events += 1
            if self.bad_events <= 5:
                log_error(f"{self.name}: event error ({kind!r}): {ex!r}")

    def _dispatch_inner(self, kind, data):
        if kind == b"a":
            self._on_ack(ACK.unpack(data[:4])[0])
        elif kind == b"E":
            self._apply(jload(data))
        elif kind == b"u":
            fid, chunk = unpack_chunk(data)
            self._upload_chunk(fid, chunk)
        elif kind == b"C":
            text = data.decode("utf-8", "replace")
            self.srv.cb.clipboard(text)
        elif kind == b"U":
            self._upload_begin(jload(data))
        elif kind == b"V":
            self._upload_end(jload(data))
        elif kind == b"B":
            self._upload_batch_done(jload(data))
        elif kind == b"L":
            self._list(jload(data))
        elif kind == b"G":
            req = jload(data)
            threading.Thread(target=self._download, args=(req,), daemon=True).start()
        elif kind == b"K":
            self.cancelled.add(jload(data).get("req"))

    # ------------------------------------------------ screen
    def _frame_cfg(self):
        return self.auto.cfg if self.preset == "auto" else self.cfg

    def _on_ack(self, seq):
        with self.flow_lock:
            rtt = self.flow.on_ack(seq)
        if rtt is not None and self.preset == "auto":
            self.auto.on_rtt(rtt)

    def _stats(self):
        rtt = self.flow.rtt
        return {"rtt": int(rtt * 1000) if rtt is not None else None,
                "fps": round(self.fps_meter.rate(), 1),
                "kbps": int(self.byte_meter.rate() / 1024),
                "lvl": self.auto.level + 1 if self.preset == "auto" else None,
                "lvls": len(AUTO_LEVELS),
                "cap": round(self.cap_ms, 1), "enc": round(self.enc_ms, 1),
                "cap_err": self.cap_err, "fg_admin": _fg_admin()}

    def _stream(self):
        """Screen stream. 4.7: a screen capture error (lock screen, UAC dialog, monitor/resolution
        change, GDI error after long uptime) no longer KILLS the session — capture is reopened,
        stats keep being sent, and the stream recovers by itself when the screen comes back."""
        enc = FrameEncoder()
        sent_idx = None
        try:
            while self.alive:
                try:
                    cap_cm = self.srv.capture_factory()
                    cap = cap_cm.__enter__()
                except Exception as ex:
                    self._capture_failed(ex)
                    time.sleep(CAPTURE_RETRY)
                    continue
                try:
                    self._refresh_monitors(cap)
                    enc.reset()
                    while self.alive:
                        # Flow control: wait if too much data is in flight (so latency doesn't build up)
                        with self.flow_lock:
                            ok = self.flow.can_send()
                        if not ok:
                            time.sleep(0.003)
                            continue
                        t0 = time.time()
                        cfg, idx = self._frame_cfg(), self.mon_index
                        if self.force or idx != sent_idx:
                            enc.reset()
                            self.force, sent_idx = False, idx
                        try:
                            size, raw = cap.grab(self.monitors[idx])
                        except Exception as ex:
                            self._capture_failed(ex)
                            break                         # reopen capture
                        if self.cap_err:
                            self.cap_err = 0
                            enc.reset()                   # the screen is back — send a full frame
                        t1 = time.time()
                        out = enc.encode(size, raw, cfg, self.view)
                        t2 = time.time()
                        self.cap_ms = 0.9 * self.cap_ms + 0.1 * (t1 - t0) * 1000
                        if out:
                            self.enc_ms = 0.9 * self.enc_ms + 0.1 * (t2 - t1) * 1000
                            fw, fh, patches = out
                            self.seq += 1
                            data = pack_frame(self.seq, fw, fh, patches)
                            with self.flow_lock:
                                self.flow.on_sent(self.seq, len(data))
                            self.ch.send(b"F", data)
                            self.fps_meter.add()
                            self.byte_meter.add(len(data))
                        time.sleep(max(0.0, 1.0 / cfg["fps"] - (time.time() - t0)))
                finally:
                    try:
                        cap_cm.__exit__(None, None, None)
                    except Exception:
                        pass
                if self.alive:
                    time.sleep(CAPTURE_RETRY)
        except Exception:
            self.ch.close()                               # only a NETWORK error closes the session

    def _heartbeat(self):
        """6.2: stats ("S" = heartbeat) are sent every second from a SEPARATE thread.
        They used to be in the screen stream loop: when capture/encoding stalled (lock screen, UAC, a heavy
        frame) the heartbeat stopped too and the remote computer dropped the connection as "dead".
        Also: if nothing arrives from the client for 20 s (dead client), release the session. This used to be
        done with a socket timeout — but that applied to SENDING too: on weak internet, when a large frame took
        longer than 20 s, the session dropped suddenly (frequent PC→PC drops)."""
        while self.alive:
            time.sleep(1.0)
            if not self.alive:
                return
            try:
                if self.ping_seen and self.ch.idle() > PING_TIMEOUT:
                    self.idle_timeout = True
                    log_error(f"{self.name}: client sent nothing for {PING_TIMEOUT:.0f} s — closing the session")
                    self.alive = False
                    self.ch.close()
                    return
                self.ch.send(b"S", self._stats())
            except Exception:
                self.alive = False
                try:
                    self.ch.close()
                except Exception:
                    pass
                return

    def _capture_failed(self, ex):
        self.cap_err += 1
        if self.cap_err in (1, 20) or self.cap_err % 600 == 0:
            log_error(f"Screen capture error ({self.cap_err}): {ex!r}")

    def _refresh_monitors(self, cap):
        """When capture is reopened, update the monitors if they changed (resolution, monitor removed)."""
        try:
            mons = cap.monitors()
        except Exception:
            return
        if not mons or mons == self.monitors:
            return
        self.monitors = mons
        if self.mon_index >= len(mons):
            self.mon_index = 0 if len(mons) < 2 else 1
        cur = mons[self.mon_index]
        self.force = True
        try:
            self.ch.send(b"R", {"monitor": self.mon_index, "w": cur["width"], "h": cur["height"]})
        except Exception:
            pass

    # ------------------------------------------------ mouse / keyboard / settings
    def _apply(self, e):
        t = e.get("t")
        if t == "ping":                   # 5.0: the client says "I'm here" (every 3 s)
            self.ping_seen = True                  # 6.2: a dead client is caught by _heartbeat (not by a socket timeout)
            return
        if t == "cfg":
            p = e.get("preset")
            if p == "auto" or p in PRESETS:
                self.preset = p
                if p != "auto":
                    self.cfg = dict(PRESETS[p])
                self.force = True
            v = e.get("view")
            if isinstance(v, list) and len(v) == 2 and all(isinstance(n, int) for n in v):
                self.view = (min(max(v[0], 64), 8192), min(max(v[1], 64), 8192))
                self.force = True
            if "monitor" in e:
                i = e["monitor"]
                if isinstance(i, int) and 0 <= i < len(self.monitors):
                    self.mon_index = i
                    self.force = True
                    cur = self.monitors[i]
                    self.ch.send(b"R", {"monitor": i, "w": cur["width"], "h": cur["height"]})
            return
        inp = self.input
        if t in ("move", "down", "up") and "x" in e and "y" in e:
            m = self.monitors[self.mon_index]
            x = m["left"] + int(min(max(float(e["x"]), 0.0), 1.0) * (m["width"] - 1))
            y = m["top"] + int(min(max(float(e["y"]), 0.0), 1.0) * (m["height"] - 1))
            inp.move(x, y)
        if t == "down":
            inp.button(e.get("b"), True)
        elif t == "up":
            inp.button(e.get("b"), False)
        elif t == "scroll":
            inp.scroll(int(e.get("dy", 0)))
        elif t in ("kd", "ku"):
            inp.key(t == "kd", special=e.get("special"), ch=e.get("ch"))

    # ------------------------------------------------ file upload (client → here)
    def _upload_begin(self, h):
        fid = h.get("fid")
        try:
            size = int(h.get("size", 0))
            if size < 0:
                raise ValueError(tr("səhv ölçü", "invalid size"))
            os.makedirs(self.inbox, exist_ok=True)
            final = safe_join(self.inbox, h.get("rel", ""))
            part = unique_path(final + ".part")
            fh = open(part, "wb")
            self.uploads[fid] = {"fh": fh, "part": part, "final": final, "size": size,
                                 "got": 0, "rel": h.get("rel")}
        except Exception as ex:
            self.uploads[fid] = {"fh": None, "err": str(ex), "rel": h.get("rel")}

    def _upload_chunk(self, fid, chunk):
        u = self.uploads.get(fid)
        if not u or not u.get("fh"):
            return
        try:
            u["got"] += len(chunk)
            if u["got"] > u["size"]:
                raise ValueError(tr("fayl gözləniləndən böyükdür", "file is larger than expected"))
            u["fh"].write(chunk)
        except Exception as ex:
            self._upload_fail(u, str(ex))

    def _upload_fail(self, u, err):
        u["err"] = err
        if u.get("fh"):
            try:
                u["fh"].close()
            except Exception:
                pass
            u["fh"] = None
        try:
            os.remove(u["part"])
        except Exception:
            pass

    def _upload_end(self, h):
        fid = h.get("fid")
        u = self.uploads.pop(fid, None)
        if u is None:
            return
        if u.get("fh"):
            if h.get("cancel"):
                self._upload_fail(u, CANCELLED_ERR)
            elif u["got"] != u["size"]:
                self._upload_fail(u, tr("fayl tam gəlmədi", "file arrived incomplete"))
            else:
                try:
                    u["fh"].close()
                    final = unique_path(u["final"])
                    os.replace(u["part"], final)
                    self.batch_count += 1
                    return
                except Exception as ex:
                    self._upload_fail(u, str(ex))
        if not h.get("cancel"):
            self.batch_errors.append(f"{u.get('rel')}: {u.get('err')}")

    def _upload_batch_done(self, h):
        count, errors = self.batch_count, self.batch_errors
        self.batch_count, self.batch_errors = 0, []
        self.ch.send(b"Y", {"batch": h.get("batch"), "ok": not errors, "count": count,
                            "folder": self.inbox, "errors": errors[:20]})
        if count or errors:
            self.srv.cb.files_received(self.inbox, count, errors)

    def _abort_uploads(self):
        for u in list(self.uploads.values()):
            if u.get("fh"):
                self._upload_fail(u, tr("bağlantı kəsildi", "connection lost"))
        self.uploads.clear()

    # ------------------------------------------------ file list
    def _list(self, req):
        path = req.get("path") or ""
        out = {"req": req.get("req"), "path": path, "entries": [], "err": None, "parent": None}
        try:
            if not path:
                out["entries"] = _root_entries()
            else:
                path = os.path.abspath(path)
                out["path"] = path
                parent = os.path.dirname(path.rstrip("\\/"))
                out["parent"] = parent if parent and parent != path else ""
                entries = []
                with os.scandir(path) as it:
                    for de in it:
                        if len(entries) >= MAX_LIST:
                            break
                        try:
                            is_dir = de.is_dir()
                            st = de.stat()
                            entries.append({"n": de.name, "p": de.path, "d": is_dir,
                                            "s": 0 if is_dir else st.st_size, "m": st.st_mtime})
                        except OSError:
                            continue
                entries.sort(key=lambda x: (not x["d"], x["n"].lower()))
                out["entries"] = entries
        except Exception as ex:
            out["err"] = str(ex)
        self.ch.send(b"l", out)

    # ------------------------------------------------ file download (here → client)
    def _next_fid(self):
        with self.fid_lock:
            self.fid_counter += 1
            return self.fid_counter

    def _download(self, req):
        rid = req.get("req")
        paths = req.get("paths") or []
        count, err = 0, None
        try:
            items = walk_paths(paths)
            total = sum(s for _, _, s in items)
            self.ch.send(b"T", {"req": rid, "total": total, "count": len(items)})
            for path, rel, size in items:
                if not self.alive or rid in self.cancelled:
                    err = CANCELLED_ERR
                    break
                fid = self._next_fid()
                self.ch.send(b"D", {"req": rid, "fid": fid, "rel": rel, "size": size})
                ok, ferr = True, None
                try:
                    with open(path, "rb") as f:
                        while True:
                            if rid in self.cancelled:
                                ok, ferr = False, CANCELLED_ERR
                                break
                            chunk = f.read(CHUNK)
                            if not chunk:
                                break
                            self.ch.send(b"d", pack_chunk(fid, chunk))
                except OSError as ex:
                    ok, ferr = False, str(ex)
                self.ch.send(b"W", {"req": rid, "fid": fid, "ok": ok, "err": ferr})
                if ok:
                    count += 1
        except Exception as ex:
            err = str(ex)
        try:
            self.ch.send(b"Z", {"req": rid, "ok": err is None, "count": count, "err": err})
        except Exception:
            pass
        self.cancelled.discard(rid)


def _root_entries():
    from . import winutil
    out = []
    for label, p in winutil.quick_folders():
        if p and os.path.isdir(p):
            out.append({"n": label, "p": p, "d": True, "s": 0, "m": 0})
    for d in winutil.drives():
        out.append({"n": d, "p": d, "d": True, "s": 0, "m": 0})
    return out
