#!/usr/bin/env python3
"""serverperf-discord.py - control this server from Discord.

A small Discord bot that answers commands in your Discord server or in a
direct message to the bot:

  /status              CPU, memory, temperatures, disks, alerts, updates
  /instances           VMs and containers and whether they're running
  /start NAME          start a VM or container
  /stop NAME           stop one (asks you to confirm with a button)
  /restart NAME        restart one (asks you to confirm with a button)
  /help                the list above

The same commands also work typed as !status, !restart win11 and so on, if
"Message Content Intent" is turned on for the bot (see --setup), or as
"@ServerPerf status" without it.

Only the Discord account that created the bot (plus any you add with
--allow) may use it, so nobody else in your Discord server can. Stop and restart always ask for a button press first.

Python 3 standard library only. It uses serverstat.py from the same folder.

  serverperf-discord.py --setup        paste the bot token, check it, print the invite link
  serverperf-discord.py --run          run the bot (install.sh makes this a service)
  serverperf-discord.py --show         show the settings (without the token)
  serverperf-discord.py --allow ID     let another Discord account use it (user ID)
  serverperf-discord.py --preview CMD  print what a command would answer, without Discord
  serverperf-discord.py --off          forget the token (the bot goes quiet)

Settings live in ~/serverperf/discord-bot.json (mode 600).
"""
import argparse
import base64
import getpass
import importlib.util
import json
import os
import random
import re
import secrets
import socket
import ssl
import struct
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
CONFIG = os.path.expanduser("~/serverperf/discord-bot.json")
STATE = os.path.expanduser("~/serverperf/discord-bot-state.json")
API = os.environ.get("SERVERPERF_DISCORD_API", "https://discord.com/api/v10")
GATEWAY = os.environ.get("SERVERPERF_DISCORD_GATEWAY")   # tests only; normally asked from Discord
UA = "DiscordBot (https://github.com/Fultzy/SSHStats_Local, 1.0)"

# Gateway intents: messages in servers and DMs, and their text (privileged:
# only if "Message Content Intent" is on in the developer portal).
GUILD_MESSAGES, DIRECT_MESSAGES, MESSAGE_CONTENT = 1 << 9, 1 << 12, 1 << 15
# Invite permissions: View Channels, Send Messages, Embed Links, Read Message History.
INVITE_PERMS = 1024 + 2048 + 16384 + 65536
CONFIRM_SECONDS = 120
NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,62}(/[A-Za-z0-9][A-Za-z0-9._-]{0,62})?$")


def log(msg):
    sys.stderr.write("serverperf-discord: %s\n" % msg)
    sys.stderr.flush()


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


def config_mtime():
    try:
        return os.stat(CONFIG).st_mtime
    except OSError:
        return None


def write_state(**kw):
    try:
        try:
            with open(STATE) as f:
                s = json.load(f)
        except (OSError, ValueError):
            s = {}
        s.update(kw)
        s["updated"] = int(time.time())
        tmp = STATE + ".new"
        with open(tmp, "w") as f:
            json.dump(s, f, indent=2)
        os.replace(tmp, STATE)
    except OSError:
        pass


# ---------------------------------------------------------------- REST
class DiscordError(Exception):
    def __init__(self, status, text):
        Exception.__init__(self, "Discord answered %s: %s" % (status, text[:300]))
        self.status = status


def rest(method, path, token=None, body=None, timeout=20):
    url = API + path
    data = None if body is None else json.dumps(body).encode("utf-8")
    headers = {"User-Agent": UA}
    if data is not None:
        headers["Content-Type"] = "application/json"
    if token:
        headers["Authorization"] = "Bot " + token
    for _ in range(5):
        req = urllib.request.Request(url, data=data, method=method, headers=headers)
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r:
                raw = r.read()
                return json.loads(raw) if raw else None
        except urllib.error.HTTPError as e:
            text = e.read().decode("utf-8", "replace")
            if e.code == 429:
                try:
                    wait = float(json.loads(text).get("retry_after", 1))
                except ValueError:
                    wait = 1.0
                time.sleep(min(wait, 30) + 0.2)
                continue
            raise DiscordError(e.code, text)
    raise DiscordError(429, "kept asking to slow down")


# ---------------------------------------------------------------- websocket
class WSClosed(Exception):
    def __init__(self, code=None, reason=""):
        Exception.__init__(self, "closed (%s) %s" % (code, reason))
        self.code = code


class WebSocket:
    """Just enough of a websocket client (RFC 6455) for Discord's gateway."""

    def __init__(self, url, timeout=30):
        u = urllib.parse.urlparse(url)
        secure = u.scheme == "wss"
        host, port = u.hostname, u.port or (443 if secure else 80)
        path = (u.path or "/") + ("?" + u.query if u.query else "")
        sock = socket.create_connection((host, port), timeout=timeout)
        if secure:
            sock = ssl.create_default_context().wrap_socket(sock, server_hostname=host)
        self.sock = sock
        self.buf = b""
        self.lock = threading.Lock()
        key = base64.b64encode(os.urandom(16)).decode()
        req = ("GET %s HTTP/1.1\r\nHost: %s\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
               "Sec-WebSocket-Key: %s\r\nSec-WebSocket-Version: 13\r\nUser-Agent: %s\r\n\r\n") % (path, host, key, UA)
        sock.sendall(req.encode())
        while b"\r\n\r\n" not in self.buf:
            chunk = sock.recv(4096)
            if not chunk:
                raise WSClosed(None, "no handshake answer")
            self.buf += chunk
            if len(self.buf) > 65536:
                raise WSClosed(None, "handshake too long")
        head, self.buf = self.buf.split(b"\r\n\r\n", 1)
        status = head.split(b"\r\n", 1)[0]
        if b" 101 " not in status + b" ":
            raise WSClosed(None, "handshake refused: %s" % status.decode("latin-1"))
        sock.settimeout(None)

    def _exact(self, n):
        while len(self.buf) < n:
            chunk = self.sock.recv(65536)
            if not chunk:
                raise WSClosed(None, "connection dropped")
            self.buf += chunk
        out, self.buf = self.buf[:n], self.buf[n:]
        return out

    def _send_frame(self, opcode, payload):
        head = bytes([0x80 | opcode])
        n = len(payload)
        if n < 126:
            head += bytes([0x80 | n])
        elif n < 65536:
            head += bytes([0x80 | 126]) + struct.pack("!H", n)
        else:
            head += bytes([0x80 | 127]) + struct.pack("!Q", n)
        mask = os.urandom(4)
        masked = bytes(b ^ mask[i % 4] for i, b in enumerate(payload))
        with self.lock:
            self.sock.sendall(head + mask + masked)

    def send(self, text):
        self._send_frame(0x1, text.encode("utf-8"))

    def recv(self):
        """Next whole text message. Answers pings; raises WSClosed on close."""
        parts, first_op = [], None
        while True:
            b0, b1 = self._exact(2)
            fin, op = b0 & 0x80, b0 & 0x0F
            n = b1 & 0x7F
            if n == 126:
                n = struct.unpack("!H", self._exact(2))[0]
            elif n == 127:
                n = struct.unpack("!Q", self._exact(8))[0]
            mask = self._exact(4) if b1 & 0x80 else None
            payload = self._exact(n)
            if mask:
                payload = bytes(b ^ mask[i % 4] for i, b in enumerate(payload))
            if op == 0x9:
                self._send_frame(0xA, payload)
                continue
            if op == 0xA:
                continue
            if op == 0x8:
                code = struct.unpack("!H", payload[:2])[0] if len(payload) >= 2 else None
                raise WSClosed(code, payload[2:].decode("utf-8", "replace"))
            if op in (0x1, 0x2):
                first_op, parts = op, [payload]
            elif op == 0x0:
                parts.append(payload)
            if fin and first_op is not None:
                return b"".join(parts).decode("utf-8")

    def close(self, code=1000):
        try:
            self._send_frame(0x8, struct.pack("!H", code))
        except OSError:
            pass
        self.abort()

    def abort(self):
        try:
            self.sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        try:
            self.sock.close()
        except OSError:
            pass


# ---------------------------------------------------------------- what the commands say
def run_collector(*args, timeout=60):
    cmd = [sys.executable, os.path.join(HERE, "serverstat.py")] + list(args)
    p = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout)
    if p.returncode != 0 and not p.stdout.strip():
        raise RuntimeError((p.stderr.decode("utf-8", "replace").strip().splitlines() or ["collector failed"])[-1])
    return json.loads(p.stdout.decode("utf-8"))


def duration(sec):
    sec = int(sec or 0)
    d, h, m = sec // 86400, sec % 86400 // 3600, sec % 3600 // 60
    if d:
        return "%dd %dh" % (d, h)
    if h:
        return "%dh %02dm" % (h, m)
    return "%dm" % m


def pct(v):
    return "?" if v is None else "%.0f%%" % v


TYPE_LABEL = {"vm": "VM", "container": "container", "docker": "Docker", "podman": "Podman"}


def status_text(r, ss):
    human = ss.human
    out = ["**%s** · up %s" % (r.get("host", "server"), duration(r.get("uptime_seconds")))]
    alerts = r.get("alerts") or []
    if alerts:
        for a in alerts[:8]:
            out.append("%s %s" % ("\U0001F534" if a.get("level") == "crit" else "\U0001F7E0", a.get("message", "")))
    else:
        out.append("\U0001F7E2 No alerts")
    c, m, t = r.get("cpu") or {}, r.get("memory") or {}, r.get("temps") or {}
    cpu = "**CPU** %s" % pct(c.get("usage_percent"))
    if t.get("cpu_celsius") is not None:
        cpu += " · %.0f °C" % t["cpu_celsius"]
    if c.get("load_avg"):
        cpu += " · load %s" % " ".join("%.2f" % x for x in c["load_avg"][:3])
    out.append(cpu)
    out.append("**Memory** %s · %s of %s" % (pct(m.get("used_percent")), human(m.get("used_bytes")), human(m.get("total_bytes"))))
    for g in r.get("gpus") or []:
        out.append("**GPU** %s · %s · %s °C" % (g.get("name", "?"), pct(g.get("usage_percent")),
                                                "?" if g.get("celsius") is None else "%.0f" % g["celsius"]))
    disks = r.get("disks") or []
    if disks:
        out.append("**Disks**")
        for d in disks[:10]:
            out.append("`%s` %s used · %s free of %s" % (d.get("mount"), pct(d.get("used_percent")),
                                                       human(d.get("free_bytes")), human(d.get("total_bytes"))))
    h = r.get("disk_health")
    if h:
        bad = [d for d in h.get("drives") or [] if d.get("problems")]
        vols = h.get("volumes") or []
        line = "**RAID** " + ", ".join("%s %s" % (v.get("raid") or v.get("id"), v.get("state")) for v in vols) if vols else "**Drives**"
        line += " · %d drive%s" % (len(h.get("drives") or []), "" if len(h.get("drives") or []) == 1 else "s")
        line += (" · problems: " + "; ".join("%s %s" % (d.get("slot"), ", ".join(d["problems"])) for d in bad[:4])) if bad else " all OK"
        out.append(line)
    ip = r.get("ipmi")
    if ip and (ip.get("power_watts") is not None or ip.get("fans")):
        bits = []
        if ip.get("power_watts") is not None:
            bits.append("%.0f W" % ip["power_watts"])
        fans = [f.get("rpm") for f in ip.get("fans") or [] if f.get("rpm")]
        if fans:
            bits.append("fans %d–%d RPM" % (min(fans), max(fans)) if min(fans) != max(fans) else "fans %d RPM" % fans[0])
        out.append("**Power** " + " · ".join(bits))
    inst = r.get("instances") or []
    if inst:
        up = sum(1 for i in inst if str(i.get("status", "")).lower() == "running")
        out.append("**Instances** %d running, %d stopped (`/instances` for the list)" % (up, len(inst) - up))
    sy = r.get("system")
    if sy:
        bits = []
        if sy.get("updates"):
            bits.append("%s updates waiting (%s security)" % (sy["updates"], sy.get("security_updates", 0)))
        if sy.get("reboot_required"):
            bits.append("restart needed")
        failed = sy.get("failed_units") or []
        if failed:
            bits.append("failed: " + ", ".join(u["unit"] for u in failed[:5]))
        out.append("**System** " + ("; ".join(bits) if bits else "up to date, no failed services"))
    return clip("\n".join(out))


def instances_text(r, ss):
    inst = r.get("instances") or []
    errs = r.get("instance_errors") or []
    if not inst:
        return clip("No VMs or containers found." + ("\n" + "\n".join(errs) if errs else ""))
    running = [i for i in inst if str(i.get("status", "")).lower() == "running"]
    others = [i for i in inst if i not in running]
    out = []
    for i in running + others:
        on = i in running
        line = "%s **%s** · %s · %s" % ("\U0001F7E2" if on else "⚪", i.get("name"),
                                       TYPE_LABEL.get(i.get("type"), i.get("type") or "?"), str(i.get("status", "?")).lower())
        if on:
            if i.get("cpu_percent") is not None:
                line += " · CPU %.0f%%" % i["cpu_percent"]
            if i.get("mem_used_bytes") is not None:
                line += " · %s RAM" % ss.human(i["mem_used_bytes"])
            if i.get("ipv4"):
                line += " · %s" % i["ipv4"]
        out.append(line)
    out += errs
    return clip("\n".join(out))


HELP = ("**ServerPerf commands**\n"
        "`/status` CPU, memory, temperatures, disks, alerts and updates\n"
        "`/instances` VMs and containers\n"
        "`/start NAME` start a VM or container\n"
        "`/stop NAME` stop one (asks first)\n"
        "`/restart NAME` restart one (asks first)\n"
        "Typed versions work too: `!status`, `!restart win11`.")


def clip(s, n=1900):
    return s if len(s) <= n else s[:n - 20].rsplit("\n", 1)[0] + "\n… (more not shown)"


SLASH_COMMANDS = [
    {"name": "status", "description": "Server status: CPU, memory, temperatures, disks, alerts"},
    {"name": "instances", "description": "List the VMs and containers"},
    {"name": "start", "description": "Start a VM or container",
     "options": [{"type": 3, "name": "name", "description": "VM or container", "required": True, "autocomplete": True}]},
    {"name": "stop", "description": "Stop a VM or container (asks first)",
     "options": [{"type": 3, "name": "name", "description": "VM or container", "required": True, "autocomplete": True}]},
    {"name": "restart", "description": "Restart a VM or container (asks first)",
     "options": [{"type": 3, "name": "name", "description": "VM or container", "required": True, "autocomplete": True}]},
    {"name": "help", "description": "What the ServerPerf bot can do"},
]
for _c in SLASH_COMMANDS:
    _c["type"] = 1
    _c["contexts"] = [0, 1]            # in servers and in a DM with the bot
    _c["integration_types"] = [0]      # installed to a server
ACTIONS = ("start", "stop", "restart")
CONFIRM = ("stop", "restart")


# ---------------------------------------------------------------- the bot
class Bot:
    def __init__(self, token, cfg, ss):
        self.token = token
        self.cfg = cfg
        self.ss = ss
        self.app_id = None
        self.me = None
        self.allowed = set(str(u) for u in cfg.get("allowed_users") or [])
        self.prefix = cfg.get("prefix") or "!"
        self.content_intent = cfg.get("message_content", True)
        self.pending = {}                 # confirm id -> {action, name, source, user, until}
        self.lock = threading.Lock()
        self.inst_cache = (0, [])
        self.busy = set()                 # instance names with an action running
        self.seq = None
        self.ws = None
        self.acked = True

    # --- startup
    def prepare(self):
        app = rest("GET", "/oauth2/applications/@me", self.token)
        self.app_id = app["id"]
        self.me = rest("GET", "/users/@me", self.token)["id"]
        # The account that made the bot may always use it, plus anyone added with --allow.
        owner = app.get("owner") or {}
        team = app.get("team")
        if team:
            self.allowed |= set(str(m["user"]["id"]) for m in team.get("members") or [] if m.get("user"))
        elif owner.get("id"):
            self.allowed.add(str(owner["id"]))
        rest("PUT", "/applications/%s/commands" % self.app_id, self.token, SLASH_COMMANDS)
        log("ready as application %s; allowed users: %s" % (self.app_id, ", ".join(sorted(self.allowed)) or "nobody"))

    # --- instances, cached briefly for autocomplete and name checks
    def instances(self, fresh=False):
        t, items = self.inst_cache
        if fresh or time.time() - t > 30:
            try:
                r = run_collector()
                items = r.get("instances") or []
                self.inst_cache = (time.time(), items)
                return r
            except Exception as e:
                log("collector: %s" % e)
        return {"instances": items}

    def find_instance(self, name):
        items = self.instances()["instances"]
        for i in items:
            if i.get("name") == name:
                return i
        low = [i for i in items if str(i.get("name", "")).lower() == name.lower()]
        if len(low) == 1:
            return low[0]
        items = self.instances(fresh=True)["instances"]
        for i in items:
            if i.get("name") == name or str(i.get("name", "")).lower() == name.lower():
                return i
        return None

    # --- gateway
    def run_once(self):
        """One gateway connection, until it drops. Returns a close code or None."""
        url = GATEWAY or rest("GET", "/gateway/bot", self.token)["url"]
        self.ws = ws = WebSocket(url + ("&" if "?" in url else "?") + "v=10&encoding=json")
        stop = threading.Event()
        try:
            hello = json.loads(ws.recv())
            if hello.get("op") != 10:
                raise WSClosed(None, "expected hello")
            interval = hello["d"]["heartbeat_interval"] / 1000.0
            self.acked = True
            threading.Thread(target=self.heartbeat, args=(ws, interval, stop), daemon=True).start()
            intents = GUILD_MESSAGES | DIRECT_MESSAGES | (MESSAGE_CONTENT if self.content_intent else 0)
            ws.send(json.dumps({"op": 2, "d": {"token": self.token, "intents": intents,
                                               "properties": {"os": "linux", "browser": "serverperf", "device": "serverperf"}}}))
            while True:
                msg = json.loads(ws.recv())
                op = msg.get("op")
                if msg.get("s") is not None:
                    self.seq = msg["s"]
                if op == 0:
                    self.dispatch(msg.get("t"), msg.get("d") or {})
                elif op == 1:
                    ws.send(json.dumps({"op": 1, "d": self.seq}))
                elif op == 11:
                    self.acked = True
                elif op == 7:
                    log("Discord asked to reconnect")
                    return None
                elif op == 9:
                    log("session invalidated; starting a new one")
                    time.sleep(random.uniform(1, 5))
                    return None
        except WSClosed as e:
            log("gateway %s" % e)
            return e.code
        except (OSError, ValueError) as e:
            log("gateway connection: %s" % e)
            return None
        finally:
            stop.set()
            ws.abort()

    def heartbeat(self, ws, interval, stop):
        if stop.wait(interval * random.random()):
            return
        while not stop.is_set():
            if not self.acked:
                log("no heartbeat answer; reconnecting")
                ws.abort()
                return
            self.acked = False
            try:
                ws.send(json.dumps({"op": 1, "d": self.seq}))
            except OSError:
                return
            if stop.wait(interval):
                return

    def dispatch(self, t, d):
        if t == "READY":
            write_state(connected=True, user=(d.get("user") or {}).get("username"), error=None,
                        guilds=len(d.get("guilds") or []), since=int(time.time()))
            log("connected as %s in %d server(s)" % ((d.get("user") or {}).get("username"), len(d.get("guilds") or [])))
        elif t == "INTERACTION_CREATE":
            threading.Thread(target=self.safe, args=(self.on_interaction, d), daemon=True).start()
        elif t == "MESSAGE_CREATE":
            threading.Thread(target=self.safe, args=(self.on_message, d), daemon=True).start()

    def safe(self, fn, d):
        try:
            fn(d)
        except Exception as e:
            log("%s: %s" % (fn.__name__, e))

    # --- replies
    def callback(self, it, kind, data=None):
        body = {"type": kind}
        if data is not None:
            body["data"] = data
        rest("POST", "/interactions/%s/%s/callback" % (it["id"], it["token"]), self.token, body)

    def edit_original(self, it, data):
        rest("PATCH", "/webhooks/%s/%s/messages/@original" % (self.app_id, it["token"]), self.token, data)

    def say(self, channel, data, reply_to=None):
        if reply_to:
            data = dict(data, message_reference={"message_id": reply_to, "fail_if_not_exists": False})
        return rest("POST", "/channels/%s/messages" % channel, self.token, data)

    @staticmethod
    def msg(text, components=None, ephemeral=False):
        d = {"content": text, "allowed_mentions": {"parse": []}}
        if components is not None:
            d["components"] = components
        if ephemeral:
            d["flags"] = 64
        return d

    # --- commands, shared by slash and typed versions. Returns (text, components) or None when deferred.
    def command(self, cmd, arg, user):
        if cmd == "help":
            return HELP, None
        if cmd == "status":
            return status_text(self.status_reading(), self.ss), None
        if cmd == "instances":
            r = self.instances(fresh=True)
            return instances_text(r, self.ss), None
        if cmd in ACTIONS:
            name = (arg or "").strip()
            if not name:
                return "Which one? For example `%s%s win11`." % (self.prefix, cmd), None
            if not NAME_RE.match(name):
                return "That isn't a VM or container name.", None
            inst = self.find_instance(name)
            if not inst:
                names = ", ".join("`%s`" % i.get("name") for i in self.instances()["instances"][:15])
                return "I can't find **%s**.%s" % (name, (" These exist: " + names) if names else ""), None
            name = inst["name"]
            running = str(inst.get("status", "")).lower() == "running"
            if cmd == "start" and running:
                return "**%s** is already running." % name, None
            if cmd == "stop" and not running:
                return "**%s** is already stopped." % name, None
            if cmd in CONFIRM:
                cid = secrets.token_hex(8)
                with self.lock:
                    now = time.time()
                    for k in [k for k, v in self.pending.items() if v["until"] < now]:
                        del self.pending[k]
                    self.pending[cid] = {"action": cmd, "name": name, "source": inst.get("source") or "incus",
                                         "user": user, "until": now + CONFIRM_SECONDS}
                verb = "Restart" if cmd == "restart" else "Stop"
                extra = "" if running or cmd == "stop" else " (it's stopped, so this starts it)"
                return ("%s **%s** (%s)%s?" % (verb, name, TYPE_LABEL.get(inst.get("type"), "instance"), extra),
                        [{"type": 1, "components": [
                            {"type": 2, "style": 4, "label": "%s %s" % (verb, name), "custom_id": "sp:yes:" + cid},
                            {"type": 2, "style": 2, "label": "Cancel", "custom_id": "sp:no:" + cid}]}])
            return None, ("run", cmd, name, inst.get("source") or "incus")
        return "I don't know that one. Try `/help`.", None

    def status_reading(self):
        r = run_collector()
        self.inst_cache = (time.time(), r.get("instances") or [])
        return r

    def do_action(self, action, name, source):
        if name in self.busy:
            return "⏳ Something is already running on **%s**; try again in a moment." % name
        self.busy.add(name)
        try:
            log("%s %s (%s)" % (action, name, source))
            res = self.ss.instance_action(action, name, source)
        except Exception as e:
            res = {"ok": False, "message": str(e)}
        finally:
            self.busy.discard(name)
            self.inst_cache = (0, self.inst_cache[1])
        if res.get("ok"):
            return "✅ %s." % res.get("message", "done").rstrip(".")
        return "❌ Couldn't %s **%s**: %s" % (action, name, res.get("message", "unknown error"))

    def allowed_user(self, uid):
        return str(uid) in self.allowed

    # --- slash commands and buttons
    def on_interaction(self, it):
        user = ((it.get("member") or {}).get("user") or it.get("user") or {}).get("id")
        kind = it.get("type")
        data = it.get("data") or {}
        if kind == 4:   # autocomplete
            typed = ""
            for o in data.get("options") or []:
                if o.get("focused"):
                    typed = str(o.get("value") or "").lower()
            want = {"start": False, "stop": True}.get(data.get("name"))
            choices = []
            if self.allowed_user(user):
                for i in self.instances()["instances"]:
                    n = str(i.get("name"))
                    on = str(i.get("status", "")).lower() == "running"
                    if typed in n.lower() and (want is None or want == on):
                        choices.append({"name": "%s (%s)" % (n, str(i.get("status", "")).lower()), "value": n})
            self.callback(it, 8, {"choices": choices[:25]})
            return
        if not self.allowed_user(user):
            self.callback(it, 4, self.msg("Sorry, only the server's owner can use this bot.", ephemeral=True))
            return
        if kind == 2:
            cmd = data.get("name")
            arg = next((o.get("value") for o in data.get("options") or [] if o.get("name") == "name"), None)
            if cmd in ("status", "instances") or (cmd in ACTIONS and cmd not in CONFIRM):
                self.callback(it, 5)    # "thinking..." while we read the server
                text, extra = self.command(cmd, arg, user)
                if text is None:
                    self.edit_original(it, self.msg("\u23F3 Starting **%s**…" % extra[2]))
                    text = self.do_action(extra[1], extra[2], extra[3])
                self.edit_original(it, self.msg(text))
                return
            text, comps = self.command(cmd, arg, user)
            self.callback(it, 4, self.msg(text, comps, ephemeral=bool(comps)))
            return
        if kind == 3:   # button
            cid = str(data.get("custom_id") or "")
            m = re.match(r"^sp:(yes|no):([0-9a-f]{16})$", cid)
            if not m:
                return
            with self.lock:
                p = self.pending.get(m.group(2))
                if p and p["user"] != user:
                    p = "other"
                elif p:
                    del self.pending[m.group(2)]
            if p == "other":
                self.callback(it, 4, self.msg("Only the person who asked can confirm this.", ephemeral=True))
                return
            if not p or p["until"] < time.time():
                self.callback(it, 7, self.msg("This button has expired. Send the command again.", []))
                return
            if m.group(1) == "no":
                self.callback(it, 7, self.msg("Cancelled. Nothing changed.", []))
                return
            verb = {"stop": "Stopping", "restart": "Restarting"}[p["action"]]
            self.callback(it, 7, self.msg("⏳ %s **%s**…" % (verb, p["name"]), []))
            text = self.do_action(p["action"], p["name"], p["source"])
            try:
                self.edit_original(it, self.msg(text, []))
            except DiscordError:
                if it.get("channel_id"):
                    self.say(it["channel_id"], self.msg(text))

    # --- typed commands: "!status", "!restart win11", or "@bot status"
    def parse_typed(self, content):
        s = (content or "").strip()
        mention = re.match(r"^<@!?%s>\s*" % re.escape(str(self.me)), s)
        if mention:
            s = s[mention.end():]
            s = s[len(self.prefix):] if s.startswith(self.prefix) else s
        elif s.startswith(self.prefix):
            s = s[len(self.prefix):]
        else:
            return None
        parts = s.split(None, 1)
        if not parts:
            return None
        cmd = parts[0].lower()
        if cmd not in ("help", "status", "instances", "list", "start", "stop", "restart"):
            return None
        cmd = {"list": "instances"}.get(cmd, cmd)
        return cmd, (parts[1] if len(parts) > 1 else None)

    def on_message(self, m):
        author = m.get("author") or {}
        if author.get("bot") or author.get("id") == self.me:
            return
        p = self.parse_typed(m.get("content"))
        if not p:
            return
        ch = m.get("channel_id")
        if not self.allowed_user(author.get("id")):
            self.say(ch, self.msg("Sorry, only the server's owner can use this bot."), m.get("id"))
            return
        cmd, arg = p
        try:
            rest("POST", "/channels/%s/typing" % ch, self.token, {})
        except DiscordError:
            pass
        text, extra = self.command(cmd, arg, author.get("id"))
        if text is None:
            sent = self.say(ch, self.msg("⏳ Starting **%s**…" % extra[2]), m.get("id"))
            text = self.do_action(extra[1], extra[2], extra[3])
            try:
                rest("PATCH", "/channels/%s/messages/%s" % (ch, sent["id"]), self.token, self.msg(text))
            except DiscordError:
                self.say(ch, self.msg(text))
            return
        self.say(ch, self.msg(text, extra), m.get("id"))


# ---------------------------------------------------------------- run loop
def run_forever():
    ss = load_serverstat()
    backoff = 5
    while True:
        cfg = load_config()
        token = cfg.get("token")
        if not token or cfg.get("enabled") is False:
            write_state(connected=False, error="no bot token set; run serverperf-discord.py --setup")
            wait_for_change(config_mtime(), 3600)
            continue
        mt = config_mtime()
        bot = Bot(token, cfg, ss)
        try:
            bot.prepare()
        except DiscordError as e:
            log(str(e))
            write_state(connected=False, error=str(e))
            if e.status == 401:
                log("the bot token was refused; run serverperf-discord.py --setup with a new one")
                wait_for_change(mt, 3600)
                continue
            wait_for_change(mt, backoff)
            backoff = min(backoff * 2, 300)
            continue
        except (OSError, ValueError, KeyError) as e:
            log("can't reach Discord: %s" % e)
            write_state(connected=False, error="can't reach Discord: %s" % e)
            wait_for_change(mt, backoff)
            backoff = min(backoff * 2, 300)
            continue
        watcher = threading.Thread(target=watch_config, args=(bot, mt), daemon=True)
        watcher.start()
        while config_mtime() == mt:
            started = time.time()
            code = bot.run_once()
            write_state(connected=False)
            if code == 4014 and bot.content_intent:
                log("Message Content Intent is off in the developer portal; typed !commands only work "
                    "when you @mention the bot. Slash commands work either way.")
                bot.content_intent = False
                write_state(note="Message Content Intent is off, so !commands need an @mention")
                continue
            if code in (4004, 4010, 4011, 4012, 4013, 4014):
                write_state(error="Discord closed the connection with code %s" % code)
                wait_for_change(mt, 3600)
                break
            backoff = 5 if time.time() - started > 60 else min(backoff * 2, 300)
            time.sleep(backoff * random.uniform(0.8, 1.2))


def wait_for_change(mt, seconds):
    end = time.time() + seconds
    while time.time() < end and config_mtime() == mt:
        time.sleep(5)


def watch_config(bot, mt):
    while config_mtime() == mt:
        time.sleep(5)
    log("settings changed; reconnecting")
    if bot.ws:
        bot.ws.abort()


# ---------------------------------------------------------------- setup
def setup(token=None):
    if token is None:
        if sys.stdin.isatty():
            print("Paste the bot token from the Discord developer portal (Bot page, Reset Token).")
            print("It won't show as you paste. Then press Enter.")
            token = getpass.getpass("Bot token: ")
        else:
            token = sys.stdin.readline()
    token = token.strip().strip('"').strip()
    if token.lower().startswith("bot "):
        token = token[4:].strip()
    if not re.match(r"^[A-Za-z0-9_.\-]{50,100}$", token):
        raise SystemExit("That doesn't look like a bot token (it's a long string with two dots in it). Nothing saved.")
    try:
        app = rest("GET", "/oauth2/applications/@me", token)
        user = rest("GET", "/users/@me", token)
    except DiscordError as e:
        if e.status == 401:
            raise SystemExit("Discord refused that token. Reset it on the Bot page and paste the new one. Nothing saved.")
        raise SystemExit(str(e))
    except (OSError, ValueError) as e:
        raise SystemExit("Couldn't reach Discord: %s" % e)
    c = load_config()
    c["token"] = token
    c["enabled"] = True
    c.setdefault("prefix", "!")
    save_config(c)
    owner = (app.get("owner") or {}).get("username") or "the bot's owner"
    content = bool((app.get("flags") or 0) & ((1 << 18) | (1 << 19)))
    print()
    print("Token works: the bot is %s." % user.get("username"))
    print("Only %s (the account that made the bot) can use it%s." % (
        owner, " and %d more added with --allow" % len(c["allowed_users"]) if c.get("allowed_users") else ""))
    if not content:
        print("Message Content Intent looks off, so typed !commands only work as \"@%s status\". "
              "Slash commands like /status work either way." % user.get("username"))
    print()
    print("Add the bot to your Discord server with this link (open it in a browser):")
    print("  https://discord.com/oauth2/authorize?client_id=%s&scope=bot+applications.commands&permissions=%d"
          % (app["id"], INVITE_PERMS))
    print()
    print("The bot service picks up the token within a few seconds. Then type /status in your Discord server.")


def show():
    c = load_config()
    try:
        with open(STATE) as f:
            st = json.load(f)
    except (OSError, ValueError):
        st = {}
    print(json.dumps({"token_set": bool(c.get("token")), "enabled": c.get("enabled", True),
                      "allowed_users": ["the bot's owner"] + [str(u) for u in c.get("allowed_users") or []],
                      "prefix": c.get("prefix") or "!", "state": st}, indent=2))


def preview(words):
    """Print what a command would answer, without Discord (for testing)."""
    class Offline(Bot):
        def __init__(self, ss):
            Bot.__init__(self, "", {}, ss)
            self.me = "0"
    b = Offline(load_serverstat())
    p = b.parse_typed("!" + " ".join(words))
    if not p:
        raise SystemExit("unknown command")
    text, extra = b.command(p[0], p[1], "preview")
    if text is None:
        print("(would %s %s now)" % (extra[1], extra[2]))
    else:
        print(text)
        if extra:
            print("[buttons: %s]" % ", ".join(c["label"] for c in extra[0]["components"]))


def main():
    ap = argparse.ArgumentParser(description="ServerPerf Discord bot")
    ap.add_argument("--setup", action="store_true", help="save the bot token (asks, or reads one line from stdin)")
    ap.add_argument("--run", action="store_true", help="run the bot")
    ap.add_argument("--show", action="store_true", help="show the settings and connection state")
    ap.add_argument("--allow", metavar="USER_ID", help="also let this Discord user ID use the bot")
    ap.add_argument("--off", action="store_true", help="forget the token")
    ap.add_argument("--preview", nargs="+", metavar="CMD", help="print what a command answers, e.g. --preview status")
    args = ap.parse_args()
    if args.setup:
        setup()
    elif args.allow:
        if not re.match(r"^\d{15,22}$", args.allow):
            raise SystemExit("A Discord user ID is a long number (Discord: Settings > Advanced > Developer Mode, then right-click a name > Copy User ID).")
        c = load_config()
        users = [str(u) for u in c.get("allowed_users") or []]
        if args.allow not in users:
            users.append(args.allow)
        c["allowed_users"] = users
        save_config(c)
        print("Allowed besides the bot's owner: %s. The bot picks this up within a few seconds." % ", ".join(users))
    elif args.off:
        c = load_config()
        c.pop("token", None)
        save_config(c)
        print("Token removed. The bot goes offline within a few seconds.")
    elif args.show:
        show()
    elif args.preview:
        preview(args.preview)
    elif args.run:
        try:
            run_forever()
        except KeyboardInterrupt:
            pass
    else:
        ap.print_help()


if __name__ == "__main__":
    main()
