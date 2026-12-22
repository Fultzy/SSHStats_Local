#!/usr/bin/env python3
"""serverperf-web.py - a password-protected web dashboard for this server.

Serves the same readings the desktop app shows (live CPU, GPU, memory,
temperatures, disks, history charts, instances and backups) to any web
browser on your home network: Windows, Linux, Mac or a phone.

Read-only: nothing on the dashboard changes the server.

Python 3 standard library only. It uses serverstat.py from the same folder.

  serverperf-web.py --set-password     set or change the login password
  serverperf-web.py --serve            run the dashboard (install.sh makes this a service)
  serverperf-web.py --url              print the address to open in a browser

Settings live in ~/serverperf/web.json (port, bind address, password hash).
By default it listens only on this server's home-network address and only
answers browsers on private (LAN) addresses.
"""
import argparse
import base64
import getpass
import hashlib
import hmac
import importlib.util
import ipaddress
import json
import os
import secrets
import subprocess
import socket
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, HTTPServer
from socketserver import ThreadingMixIn
from urllib.parse import urlparse, parse_qs

HERE = os.path.dirname(os.path.abspath(__file__))
CONFIG = os.path.expanduser("~/serverperf/web.json")
DEFAULT_PORT = 8765
COOKIE = "sp_session"
SESSION_DAYS = 30
PBKDF2_ITER = 200000
LIVE_INTERVAL = 2.0


def load_serverstat():
    path = os.path.join(HERE, "serverstat.py")
    spec = importlib.util.spec_from_file_location("serverstat", path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


# ---------------------------------------------------------------- settings
def load_config():
    try:
        with open(CONFIG) as f:
            c = json.load(f)
        return c if isinstance(c, dict) else {}
    except (OSError, ValueError):
        return {}


def save_config(c):
    os.makedirs(os.path.dirname(CONFIG), exist_ok=True)
    tmp = CONFIG + ".new"
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as f:
        json.dump(c, f, indent=2)
    os.chmod(tmp, 0o600)
    os.replace(tmp, CONFIG)


def hash_password(pw, salt=None, iterations=PBKDF2_ITER):
    salt = salt or secrets.token_bytes(16)
    h = hashlib.pbkdf2_hmac("sha256", pw.encode("utf-8"), salt, iterations)
    return {"salt": base64.b64encode(salt).decode(), "hash": base64.b64encode(h).decode(), "iterations": iterations}


def check_password(pw, rec):
    try:
        salt = base64.b64decode(rec["salt"])
        want = base64.b64decode(rec["hash"])
        got = hashlib.pbkdf2_hmac("sha256", pw.encode("utf-8"), salt, int(rec.get("iterations", PBKDF2_ITER)))
    except (KeyError, ValueError, TypeError):
        return False
    return hmac.compare_digest(got, want)


def set_password(pw):
    if len(pw) < 6:
        raise SystemExit("Password must be at least 6 characters.")
    c = load_config()
    c["password"] = hash_password(pw)
    c["secret"] = secrets.token_hex(32)   # new secret: every old login is signed out
    save_config(c)


def lan_address():
    """This server's address on the home network: the one the default route uses."""
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        s.connect(("192.0.2.1", 9))   # nothing is sent; this only picks the route
        return s.getsockname()[0]
    except OSError:
        return None
    finally:
        s.close()


def bind_address(c):
    b = c.get("bind") or "lan"
    if b == "lan":
        return lan_address() or "127.0.0.1"
    return b


def client_allowed(ip, c):
    if c.get("allow_any_client"):
        return True
    try:
        a = ipaddress.ip_address(ip)
    except ValueError:
        return False
    if getattr(a, "ipv4_mapped", None):
        a = a.ipv4_mapped
    # 100.64.0.0/10 is carrier-grade NAT space, which Tailscale uses for its VPN.
    return a.is_private or a.is_loopback or a.is_link_local or (a.version == 4 and a in ipaddress.ip_network("100.64.0.0/10"))


# ---------------------------------------------------------------- sessions
def make_token(secret, days=SESSION_DAYS):
    exp = str(int(time.time()) + days * 86400)
    nonce = secrets.token_hex(8)
    msg = exp + "." + nonce
    sig = hmac.new(secret.encode(), msg.encode(), hashlib.sha256).hexdigest()
    return msg + "." + sig


def token_ok(tok, secret):
    try:
        exp, nonce, sig = tok.split(".")
        want = hmac.new(secret.encode(), (exp + "." + nonce).encode(), hashlib.sha256).hexdigest()
        return hmac.compare_digest(sig, want) and int(exp) > time.time()
    except (ValueError, AttributeError):
        return False


class LoginGuard:
    """Slow down password guessing: after 5 misses from one address, wait a minute (doubling)."""

    def __init__(self):
        self.lock = threading.Lock()
        self.fails = {}   # ip -> [count, locked_until]

    def wait_left(self, ip):
        with self.lock:
            f = self.fails.get(ip)
            return max(0, int(f[1] - time.time())) if f else 0

    def failed(self, ip):
        with self.lock:
            f = self.fails.setdefault(ip, [0, 0])
            f[0] += 1
            if f[0] >= 5:
                f[1] = time.time() + 60 * (2 ** min(6, f[0] - 5))

    def ok(self, ip):
        with self.lock:
            self.fails.pop(ip, None)


# ---------------------------------------------------------------- live readings
class Live:
    """One shared sampler for every open browser. It only runs while someone
    is watching, so an idle dashboard costs nothing."""

    def __init__(self, ss):
        self.ss = ss
        self.cond = threading.Condition()
        self.latest = None
        self.seq = 0
        self.watchers = 0
        self.last_wanted = 0
        self.thread = None
        self.instances = ss.InstanceWatcher(5.0)
        self.system = ss.SystemWatcher()
        self.backups = ss.BackupWatcher()
        self.ai = ss.AiWatcher()
        self.started_bg = False

    def want(self):
        with self.cond:
            self.last_wanted = time.time()
            if self.thread is None or not self.thread.is_alive():
                self.thread = threading.Thread(target=self.loop, name="live", daemon=True)
                self.thread.start()

    def loop(self):
        ss = self.ss
        if not self.started_bg:
            self.started_bg = True
            self.instances.start()
            self.system.start()
            self.backups.start()
            self.ai.start()
        sampler = ss.Sampler(self.instances, self.system, self.backups)
        engine = ss.AlertEngine(ss.DEFAULT_ALERTS_FILE)
        engine.seed(ss.DEFAULT_DB)
        time.sleep(1.0)
        while True:
            with self.cond:
                if self.watchers == 0 and time.time() - self.last_wanted > 30:
                    self.thread = None
                    return
            start = time.time()
            try:
                r = sampler.sample()
                self.ai.add_to(r)
                r["alerts"], _ = engine.update(ss.summarize(r), time.time())
            except Exception as e:  # keep serving; show the problem instead
                r = {"error": "reading failed: %s" % e, "time": int(time.time())}
            with self.cond:
                self.latest = r
                self.seq += 1
                self.cond.notify_all()
            time.sleep(max(0.2, LIVE_INTERVAL - (time.time() - start)))


class NetLive:
    """The Network page's feed (connections and interfaces). Like Live it only
    runs while a browser has the page open, and stops 30 s after the last look."""

    def __init__(self, ss):
        self.ss = ss
        self.lock = threading.Lock()
        self.latest = None
        self.last_wanted = 0
        self.thread = None

    def get(self):
        with self.lock:
            self.last_wanted = time.time()
            if self.thread is None or not self.thread.is_alive():
                self.thread = threading.Thread(target=self.loop, name="net", daemon=True)
                self.thread.start()
            return self.latest

    def loop(self):
        feed = self.ss.NetWatcher().feed(3)
        try:
            for r in feed:
                with self.lock:
                    self.latest = r
                    if time.time() - self.last_wanted > 30:
                        self.thread = None
                        self.latest = None
                        return
        except Exception as e:
            with self.lock:
                self.latest = {"error": "reading failed: %s" % e}
                self.thread = None
        finally:
            feed.close()


class Cached:
    """A slow report (backups) computed at most once per `ttl` seconds."""

    def __init__(self, fn, ttl):
        self.fn, self.ttl = fn, ttl
        self.lock = threading.Lock()
        self.value, self.at = None, 0

    def get(self):
        with self.lock:
            if self.value is None or time.time() - self.at > self.ttl:
                try:
                    self.value = self.fn()
                except Exception as e:
                    self.value = {"error": str(e)}
                self.at = time.time()
            return self.value


def security_report():
    """Firewall, open ports and SSH settings, read-only, from the root helper (the Security window's data)."""
    helper = "/usr/local/lib/serverperf/serverperf-admin"
    if not os.path.exists(helper):
        return {"error": "Server controls aren't set up on this server (run the server update)."}
    try:
        p = subprocess.run(["sudo", "-n", helper, "security-status"], stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                           universal_newlines=True, timeout=90)
    except (OSError, subprocess.SubprocessError) as e:
        return {"error": "couldn't ask the helper: %s" % e}
    line = next((l for l in reversed(p.stdout.splitlines()) if l.startswith("{")), None)
    if line is None:
        return {"error": (p.stderr.strip() or "no answer from the helper")[-300:]}
    r = json.loads(line)
    if not r.get("ok"):
        m = r.get("message") or "the helper said no"
        return {"error": "The ServerPerf helper is too old for this page. Run the server update." if "unknown action" in m else m}
    return r


# ---------------------------------------------------------------- web server
class Server(ThreadingMixIn, HTTPServer):
    daemon_threads = True
    allow_reuse_address = True
    tls = False

    def handle_error(self, request, client_address):
        # A phone that drops off Wi-Fi, or a browser that refuses the certificate, isn't worth a traceback.
        e = sys.exc_info()[1]
        if isinstance(e, (ConnectionError, TimeoutError)) or type(e).__module__ == "ssl":
            return
        super().handle_error(request, client_address)


def make_handler(ss, live, guard, backups, page_path, net, security=None):
    web_dir = os.path.dirname(page_path)

    class H(BaseHTTPRequestHandler):
        server_version = "ServerPerf"
        sys_version = ""

        def log_message(self, fmt, *a):
            pass   # quiet; login failures are logged below

        # -- helpers
        def cfg(self):
            return load_config()

        def send(self, code, body, ctype="application/json", extra=None):
            if isinstance(body, (dict, list)):
                body = json.dumps(body, separators=(",", ":"))
            if isinstance(body, str):
                body = body.encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", ctype + ("; charset=utf-8" if "json" in ctype or "html" in ctype or "javascript" in ctype else ""))
            self.send_header("Content-Length", str(len(body)))
            self.security_headers()
            for k, v in (extra or {}).items():
                self.send_header(k, v)
            self.end_headers()
            if self.command != "HEAD":
                self.wfile.write(body)

        def security_headers(self):
            self.send_header("Cache-Control", "no-store")
            self.send_header("X-Frame-Options", "DENY")
            self.send_header("X-Content-Type-Options", "nosniff")
            self.send_header("Referrer-Policy", "no-referrer")
            self.send_header("Content-Security-Policy",
                             "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; "
                             "img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'")

        def cookie(self):
            raw = self.headers.get("Cookie") or ""
            for part in raw.split(";"):
                k, _, v = part.strip().partition("=")
                if k == COOKIE:
                    return v
            return None

        def authed(self, c):
            tok = self.cookie()
            return bool(tok and c.get("secret") and token_ok(tok, c["secret"]))

        def same_origin(self):
            o = self.headers.get("Origin")
            if not o:
                return True   # old browsers; the cookie is SameSite=Strict anyway
            return urlparse(o).netloc == (self.headers.get("Host") or "")

        def gate(self):
            """Common checks. Returns the config, or None after answering."""
            c = self.cfg()
            if not client_allowed(self.client_address[0], c):
                self.send(403, {"error": "This dashboard only answers devices on the home network."})
                return None
            return c

        # -- routes
        def do_HEAD(self):
            self.do_GET()

        def do_GET(self):
            c = self.gate()
            if c is None:
                return
            u = urlparse(self.path)
            if u.path in ("/", "/index.html"):
                try:
                    with open(page_path, "rb") as f:
                        return self.send(200, f.read(), "text/html")
                except OSError:
                    return self.send(500, "Dashboard page missing: %s (run install.sh again)" % page_path, "text/plain")
            if u.path == "/favicon.svg":
                return self.send(200, FAVICON, "image/svg+xml")
            if u.path in STATIC:
                # Home-screen app files (manifest, icons, service worker). No login needed: nothing private in them.
                name, ctype = STATIC[u.path]
                try:
                    with open(os.path.join(web_dir, name), "rb") as f:
                        body = f.read()
                except OSError:
                    return self.send(404, {"error": "not found"})
                extra = {"Service-Worker-Allowed": "/"} if name == "sw.js" else None
                return self.send(200, body, ctype, extra)
            if not u.path.startswith("/api/"):
                return self.send(404, {"error": "not found"})
            if u.path == "/api/me":
                return self.send(200, {"authed": self.authed(c), "has_password": bool(c.get("password")),
                                       "host": socket.gethostname(), "display": ss.load_display()})
            if not self.authed(c):
                return self.send(401, {"error": "login needed"})
            q = parse_qs(u.query)
            if u.path == "/api/live":
                return self.stream_live()
            if u.path == "/api/now":
                live.want()
                with live.cond:
                    if live.latest is None:
                        live.cond.wait(6)
                    return self.send(200, live.latest or {"error": "no reading yet"})
            if u.path == "/api/history":
                try:
                    span = ss.parse_span((q.get("span") or ["1h"])[0])
                    points = int((q.get("points") or ["240"])[0])
                except ValueError:
                    return self.send(400, {"error": "bad span"})
                span = max(300, min(span, 400 * 86400))
                return self.send(200, ss.history(ss.DEFAULT_DB, span, points))
            if u.path == "/api/backups":
                return self.send(200, backups.get())
            if u.path == "/api/security":
                return self.send(200, security.get() if security else {"error": "not available"})
            if u.path == "/api/network":
                r = net.get()
                for _ in range(40):
                    if r is not None:
                        break
                    time.sleep(0.1)
                    r = net.get()
                if r is None:
                    return self.send(200, {"waiting": True})
                me, port = self.client_address[0], self.server.server_address[1]
                if r.get("connections"):
                    r = dict(r)
                    r["connections"] = [dict(x, note="this browser") if x.get("remote") == me and x.get("lport") == port else x
                                        for x in r["connections"]]
                return self.send(200, r)
            return self.send(404, {"error": "not found"})

        def do_POST(self):
            c = self.gate()
            if c is None:
                return
            if not self.same_origin():
                return self.send(403, {"error": "cross-site request refused"})
            u = urlparse(self.path)
            n = int(self.headers.get("Content-Length") or 0)
            if n > 10000:
                return self.send(413, {"error": "too large"})
            try:
                body = json.loads(self.rfile.read(n) or b"{}")
            except ValueError:
                body = {}
            ip = self.client_address[0]
            secure = "; Secure" if getattr(self.server, "tls", False) else ""
            if u.path == "/api/login":
                left = guard.wait_left(ip)
                if left:
                    return self.send(429, {"error": "Too many wrong passwords. Try again in %d s." % left})
                if not c.get("password"):
                    return self.send(400, {"error": "No password set yet. On the server run: python3 ~/serverperf/serverperf-web.py --set-password"})
                if not check_password(str(body.get("password", "")), c["password"]):
                    guard.failed(ip)
                    sys.stderr.write("serverperf-web: wrong password from %s\n" % ip)
                    time.sleep(1.0)
                    return self.send(401, {"error": "Wrong password."})
                guard.ok(ip)
                tok = make_token(c["secret"])
                return self.send(200, {"ok": True}, extra={
                    "Set-Cookie": "%s=%s; Path=/; Max-Age=%d; HttpOnly; SameSite=Strict%s" % (COOKIE, tok, SESSION_DAYS * 86400, secure)})
            if u.path == "/api/logout":
                return self.send(200, {"ok": True}, extra={
                    "Set-Cookie": "%s=; Path=/; Max-Age=0; HttpOnly; SameSite=Strict%s" % (COOKIE, secure)})
            return self.send(404, {"error": "not found"})

        def stream_live(self):
            """Server-sent events: one JSON reading every couple of seconds."""
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.security_headers()
            self.send_header("Connection", "keep-alive")
            self.end_headers()
            with live.cond:
                live.watchers += 1
            live.want()
            seen = -1
            try:
                self.wfile.write(b"retry: 3000\n\n")
                self.wfile.flush()
                while True:
                    with live.cond:
                        if live.latest is None or live.seq == seen:
                            live.cond.wait(15)
                        r, s = live.latest, live.seq
                    if r is None or s == seen:
                        self.wfile.write(b": ping\n\n")
                    else:
                        seen = s
                        self.wfile.write(b"data: " + json.dumps(r, separators=(",", ":")).encode() + b"\n\n")
                    self.wfile.flush()
                    if not token_ok(self.cookie() or "", self.cfg().get("secret") or ""):
                        break   # password changed while watching
            except (BrokenPipeError, ConnectionResetError, OSError):
                pass
            finally:
                with live.cond:
                    live.watchers -= 1
                    live.last_wanted = time.time()

    return H


# Files the phone "add to home screen" app needs, served from web/ next to index.html.
STATIC = {
    "/manifest.webmanifest": ("manifest.webmanifest", "application/manifest+json"),
    "/sw.js": ("sw.js", "text/javascript"),
    "/icons/icon-192.png": ("icons/icon-192.png", "image/png"),
    "/icons/icon-512.png": ("icons/icon-512.png", "image/png"),
    "/icons/icon-maskable-512.png": ("icons/icon-maskable-512.png", "image/png"),
    "/icons/apple-touch-icon.png": ("icons/apple-touch-icon.png", "image/png"),
    "/apple-touch-icon.png": ("icons/apple-touch-icon.png", "image/png"),
}

FAVICON = ('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><rect width="32" height="32" rx="7" fill="#14161a"/>'
           '<rect x="6" y="17" width="4" height="9" rx="1.5" fill="#26a69a"/><rect x="12" y="12" width="4" height="14" rx="1.5" fill="#29b6c6"/>'
           '<rect x="18" y="8" width="4" height="18" rx="1.5" fill="#3fb0e8"/><rect x="24" y="5" width="4" height="21" rx="1.5" fill="#4fc3f7"/></svg>')


def url_for(c):
    host = bind_address(c)
    if host in ("0.0.0.0", "::", ""):
        host = lan_address() or socket.gethostname()
    if tls_files(c):
        host = c.get("tls_host") or host
    return "%s://%s:%d/" % ("https" if tls_files(c) else "http", host, int(c.get("port") or DEFAULT_PORT))


def tls_files(c):
    """(cert, key) when HTTPS is set up, else None."""
    cert, key = c.get("tls_cert"), c.get("tls_key")
    return (cert, key) if cert and key else None


def reload_cert(ctx, c):
    """Pick up a renewed certificate (Tailscale and Let's Encrypt ones last 90 days) without a restart."""
    cert, key = (os.path.expanduser(x) for x in tls_files(c))
    def stamp():
        try:
            return (os.path.getmtime(cert), os.path.getmtime(key))
        except OSError:
            return None
    seen = stamp()
    while True:
        time.sleep(3600)
        now = stamp()
        if now and now != seen:
            try:
                ctx.load_cert_chain(cert, key)
                seen = now
                sys.stderr.write("serverperf-web: loaded the renewed certificate\n")
            except (OSError, ValueError) as e:
                sys.stderr.write("serverperf-web: renewed certificate didn't load (%s)\n" % e)


def tls_context(c):
    import ssl
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    ctx.minimum_version = ssl.TLSVersion.TLSv1_2
    cert, key = tls_files(c)
    ctx.load_cert_chain(os.path.expanduser(cert), os.path.expanduser(key))
    return ctx


def serve(args):
    ss = load_serverstat()
    c = load_config()
    if not c.get("secret"):
        c["secret"] = secrets.token_hex(32)
        save_config(c)
    if not c.get("password"):
        sys.stderr.write("serverperf-web: no password set yet; run serverperf-web.py --set-password\n")
    host = args.bind or bind_address(c)
    port = args.port or int(c.get("port") or DEFAULT_PORT)
    live = Live(ss)
    backups = Cached(ss.backups_report, 60)
    page = os.path.join(HERE, "web", "index.html")
    httpd = None
    for attempt in range(30):   # at boot the network address can take a moment to appear
        try:
            httpd = Server((host, port), make_handler(ss, live, LoginGuard(), backups, page, NetLive(ss), Cached(security_report, 60)))
            break
        except OSError as e:
            sys.stderr.write("serverperf-web: can't listen on %s:%d yet (%s)\n" % (host, port, e))
            time.sleep(2)
            if args.bind is None:
                host = bind_address(load_config())
    if httpd is None:
        raise SystemExit(1)
    scheme = "http"
    if tls_files(c):
        try:
            ctx = tls_context(c)
            # The handshake then happens in each request's own thread, so a slow phone can't hold up the others.
            httpd.socket = ctx.wrap_socket(httpd.socket, server_side=True, do_handshake_on_connect=False)
            httpd.tls = True
            scheme = "https"
            threading.Thread(target=reload_cert, args=(ctx, c), daemon=True).start()
        except (OSError, ValueError) as e:
            # Stay reachable over plain HTTP rather than not at all; the log says why.
            sys.stderr.write("serverperf-web: HTTPS is set up but the certificate can't be loaded (%s); serving plain HTTP\n" % e)
    sys.stderr.write("serverperf-web: dashboard on %s://%s:%d/\n" % (scheme, host, port))
    httpd.serve_forever()


def main():
    ap = argparse.ArgumentParser(description="ServerPerf web dashboard")
    ap.add_argument("--serve", action="store_true", help="run the dashboard")
    ap.add_argument("--set-password", action="store_true", help="set the login password (asks, or reads one line from stdin)")
    ap.add_argument("--has-password", action="store_true", help="exit 0 if a password is set")
    ap.add_argument("--url", action="store_true", help="print the dashboard address")
    ap.add_argument("--port", type=int, help="port (default %d, or as saved)" % DEFAULT_PORT)
    ap.add_argument("--bind", help="address to listen on: lan (default), 0.0.0.0, 127.0.0.1 or an address")
    ap.add_argument("--tls-cert", metavar="FILE", help="with --save: serve HTTPS with this certificate (PEM, full chain)")
    ap.add_argument("--tls-key", metavar="FILE", help="with --save: the certificate's private key (PEM)")
    ap.add_argument("--tls-host", metavar="NAME", help="with --save: the name on the certificate, used in the printed address")
    ap.add_argument("--no-tls", action="store_true", help="with --save: go back to plain HTTP")
    ap.add_argument("--save", action="store_true", help="with --port/--bind/--tls-*: remember them in web.json")
    args = ap.parse_args()

    if args.save and (args.port or args.bind or args.tls_cert or args.tls_key or args.tls_host or args.no_tls):
        c = load_config()
        if args.port:
            c["port"] = args.port
        if args.bind:
            c["bind"] = args.bind
        if args.no_tls:
            for k in ("tls_cert", "tls_key", "tls_host"):
                c.pop(k, None)
        if args.tls_cert or args.tls_key:
            if not (args.tls_cert and args.tls_key):
                raise SystemExit("Give both --tls-cert and --tls-key.")
            c["tls_cert"], c["tls_key"] = os.path.abspath(os.path.expanduser(args.tls_cert)), os.path.abspath(os.path.expanduser(args.tls_key))
            try:
                tls_context(c)
            except (OSError, ValueError) as e:
                raise SystemExit("That certificate and key don't load: %s" % e)
        if args.tls_host:
            c["tls_host"] = args.tls_host
        save_config(c)
        print("Saved. Restart with: sudo systemctl restart serverperf-web")
        return
    if args.has_password:
        sys.exit(0 if load_config().get("password") else 1)
    if args.set_password:
        if sys.stdin.isatty():
            pw = getpass.getpass("New dashboard password: ")
            if getpass.getpass("Same again: ") != pw:
                raise SystemExit("The two didn't match; nothing changed.")
        else:
            pw = sys.stdin.readline().rstrip("\r\n")
        set_password(pw)
        print("Dashboard password saved. Anyone logged in before has to log in again.")
        return
    if args.url:
        print(url_for(load_config()))
        return
    if args.serve:
        serve(args)
        return
    ap.print_help()


if __name__ == "__main__":
    main()
