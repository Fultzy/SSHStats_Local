#!/usr/bin/env python3
"""Serve the web dashboard (server/web/index.html) with made-up readings.

Used to take the README screenshots without showing a real server:
    python3 docs/demo/demo_web.py --port 8765
then open http://127.0.0.1:8765/ (no password). Every reading here is fake.
"""
import argparse
import json
import math
import os
import random
import time
from http.server import BaseHTTPRequestHandler, HTTPServer
from socketserver import ThreadingMixIn
from urllib.parse import urlparse, parse_qs

HERE = os.path.dirname(os.path.abspath(__file__))
PAGE = os.path.join(HERE, "..", "..", "server", "web", "index.html")
GB = 1024 ** 3
MB = 1024 ** 2
T0 = time.time()
HOST = "homelab"


def wave(t, period, lo, hi, phase=0.0, noise=0.0):
    v = lo + (hi - lo) * (0.5 + 0.5 * math.sin(2 * math.pi * t / period + phase))
    return max(0.0, v + random.uniform(-noise, noise))


def live():
    t = time.time() - T0
    cpu = wave(t, 40, 18, 46, noise=5)
    cores = [max(0, min(100, cpu + random.uniform(-15, 25))) for _ in range(8)]
    gpu = wave(t, 26, 35, 78, 1.0, 6)
    mem_used = 13.4 * GB + wave(t, 60, 0, 1.2 * GB)
    total = 32 * GB
    now = int(time.time())
    inst = [
        ("plex", "running", "container", "incus", "ubuntu/24.04", "10.42.0.11", 8 + gpu / 6, 4, 2.1 * GB, 4 * GB, 18 * GB, 2400000, 95000, 61, 3),
        ("home-assistant", "running", "vm", "incus", "haos", "10.42.0.12", wave(t, 30, 3, 9, 2), 2, 1.6 * GB, 4 * GB, 32 * GB, 42000, 18000, 0, 5),
        ("pihole", "running", "container", "incus", "debian/12", "10.42.0.13", wave(t, 20, 0.5, 2), 1, 180 * MB, 512 * MB, 1.9 * GB, 12000, 9000, 24, 2),
        ("dev-desktop", "running", "vm", "incus", "ubuntu/24.04/desktop", "10.42.0.20", wave(t, 35, 6, 22, 4), 4, 3.8 * GB, 8 * GB, 41 * GB, 150000, 31000, 0, 1),
        ("grafana", "running", "container", "docker", "grafana/grafana", "", wave(t, 25, 1, 4, 1), 0, 240 * MB, 0, 0, 9000, 21000, 14, 0),
        ("minecraft", "stopped", "container", "incus", "ubuntu/22.04", "", 0, 4, 0, 6 * GB, 12 * GB, None, None, None, 4),
    ]
    instances = []
    for (n, st, ty, src, img, ip, c, cl, mu, ml, du, rx, tx, pr, sn) in inst:
        i = {"name": n, "status": st, "type": ty, "source": src, "image": img, "ipv4": ip,
             "cpu_percent": round(c, 1), "cpu_limit": cl, "mem_used_bytes": int(mu), "mem_limit_bytes": int(ml),
             "disk_used_bytes": int(du), "snapshots": [{"name": "snap%d" % k} for k in range(sn)]}
        if st == "running":
            i.update({"rx_bps": int(rx * random.uniform(.7, 1.3)), "tx_bps": int(tx * random.uniform(.7, 1.3))})
            if pr:
                i["processes"] = pr
        instances.append(i)
    cpu_t = 48 + cpu / 4 + random.uniform(-1, 1)
    return {
        "version": 1, "host": HOST, "time": now, "uptime_seconds": 1234567 + int(t),
        "cpu": {"model": "Intel Xeon E3-1270 v6 @ 3.80GHz", "usage_percent": round(cpu, 1),
                "per_core_percent": [round(v, 1) for v in cores], "freq_mhz": 3800 + int(random.uniform(-300, 300)),
                "load_avg": [round(cpu / 12, 2), round(cpu / 13, 2), 2.41], "count": 8},
        "memory": {"total_bytes": total, "used_bytes": int(mem_used), "available_bytes": int(total - mem_used - 2 * GB),
                   "cached_bytes": int(9.2 * GB), "used_percent": round(100 * mem_used / total, 1),
                   "swap_total_bytes": 4 * GB, "swap_used_bytes": int(310 * MB), "swap_used_percent": 7.6},
        "temps": {"cpu_celsius": round(cpu_t), "sensors": [
            {"chip": "coretemp", "label": "Package id 0", "celsius": round(cpu_t)},
            {"chip": "coretemp", "label": "Core 0", "celsius": round(cpu_t - 2)},
            {"chip": "coretemp", "label": "Core 1", "celsius": round(cpu_t - 1)},
            {"chip": "nvme", "label": "Composite", "celsius": 44},
            {"chip": "pch_skylake", "label": "temp1", "celsius": 51}]},
        "gpus": [{"index": 0, "vendor": "nvidia", "name": "Quadro P2000", "usage_percent": round(gpu),
                  "mem_used_bytes": int(2.3 * GB), "mem_total_bytes": 5 * GB, "celsius": round(52 + gpu / 6),
                  "power_watts": 30 + gpu / 3, "power_limit_watts": 75, "fan_percent": round(38 + gpu / 5)}],
        "disks": [
            {"device": "/dev/sda2", "mount": "/", "fs": "ext4", "total_bytes": 457 * GB, "used_bytes": 112 * GB, "free_bytes": 322 * GB, "used_percent": 24.5},
            {"device": "/dev/sdb1", "mount": "/srv/media", "fs": "ext4", "total_bytes": 3630 * GB, "used_bytes": 2470 * GB, "free_bytes": 1160 * GB, "used_percent": 68.0},
            {"device": "/dev/sdc1", "mount": "/mnt/backup", "fs": "ext4", "total_bytes": 1820 * GB, "used_bytes": 1666 * GB, "free_bytes": 154 * GB, "used_percent": 91.5}],
        "disk_io": [{"name": "sda", "read_bps": int(wave(t, 18, 0, 3 * MB, 0, MB / 3)), "write_bps": int(wave(t, 22, 0.2 * MB, 6 * MB, 2, MB / 2))},
                    {"name": "sdb", "read_bps": int(wave(t, 30, 5 * MB, 24 * MB, 1, 2 * MB)), "write_bps": 0}],
        "network": [{"name": "eno1", "rx_bps": int(wave(t, 24, 0.4 * MB, 3.5 * MB, 0, MB / 4)), "tx_bps": int(wave(t, 30, 2 * MB, 9 * MB, 1.5, MB / 2))}],
        "instances": instances, "instance_errors": [],
        "backup_sets": [
            {"name": "Nightly VM exports", "path": "/mnt/backup/incus", "tool": "incus export", "size_bytes": 412 * GB, "size_partial": False,
             "newest": now - 6 * 3600, "instance": "win11", "mount": "/mnt/backup", "copies": 7},
            {"name": "Media mirror", "path": "/mnt/backup/media", "tool": "rsync", "size_bytes": 1210 * GB, "size_partial": False,
             "newest": now - 26 * 3600, "instance": None, "mount": "/mnt/backup", "copies": None}],
        "storage_pools": [
            {"name": "fast", "source": "incus", "driver": "lvm", "backing": "fast-vg", "parent_mount": None,
             "total_bytes": 1787 * GB, "used_bytes": 73 * GB, "free_bytes": 1714 * GB, "used_percent": 4.1,
             "instances": [
                 {"name": "apps", "type": "container", "status": "running", "used_bytes": int(3.6 * GB), "total_bytes": 49 * GB, "used_percent": 8.0, "mount": "/var/lib/incus/storage-pools/fast/containers/apps"},
                 {"name": "dev", "type": "container", "status": "running", "used_bytes": 5 * GB, "total_bytes": 98 * GB, "used_percent": 5.4, "mount": "/var/lib/incus/storage-pools/fast/containers/dev"},
                 {"name": "game", "type": "container", "status": "stopped", "used_bytes": int(6.1 * GB), "total_bytes": 49 * GB, "used_percent": 13.1, "mount": None},
                 {"name": "desktop", "type": "vm", "status": "running", "used_bytes": int(6.3 * GB), "total_bytes": 40 * GB, "used_percent": 15.7, "mount": None},
                 {"name": "win11", "type": "vm", "status": "running", "used_bytes": int(29.6 * GB), "total_bytes": 80 * GB, "used_percent": 37.0, "mount": None, "snapshots": 4, "snapshot_newest": now - 3 * 3600}]},
            {"name": "default", "source": "incus", "driver": "dir", "backing": "/srv/media/incus", "parent_mount": "/srv/media",
             "total_bytes": 3630 * GB, "used_bytes": 2470 * GB, "free_bytes": 1160 * GB, "used_percent": 68.0,
             "instances": [{"name": "media", "type": "container", "status": "running", "used_bytes": int(12.4 * GB), "total_bytes": None, "used_percent": None, "mount": None}]}],
        "logins": {"time": now, "age_seconds": 5, "source": "journal", "error": None, "days": 7, "window": 600,
                   "logins_today": 184, "failed_recent": 0, "failed_recent_ips": 0, "failed_24h": 37, "failed_ips_24h": 2,
                   "sources": [{"user": "admin", "ip": "192.168.1.20", "kind": "lan", "count": 1210, "today": 183, "first": now - 6 * 86400,
                                "last": now - 40, "methods": ["publickey"], "key": "ED25519 SHA256:q2demoKeyFingerprint8hJk"},
                               {"user": "admin", "ip": "192.168.1.31", "kind": "lan", "count": 3, "today": 1, "first": now - 3 * 86400,
                                "last": now - 7200, "methods": ["publickey"], "key": "RSA SHA256:demoLaptopKey0Zx"}],
                   "failed": [{"ip": "198.51.100.23", "kind": "internet", "tries": 31, "recent": 0, "first": now - 30000,
                               "last": now - 26000, "users": ["root", "ubuntu", "test"]},
                              {"ip": "192.168.1.31", "kind": "lan", "tries": 6, "recent": 0, "first": now - 7300,
                               "last": now - 7250, "users": ["admin"]}],
                   "new": []},
        "system": {"failed_units": [], "updates": 7, "security_updates": 2, "apt_checked": now - 5 * 3600, "reboot_required": False},
        "ipmi": {"time": now - 20, "age_seconds": 20, "power_watts": round(118 + cpu * 0.9 + gpu * 0.3),
                 "fans": [{"name": "Fan1", "rpm": 2280 + int(random.uniform(-40, 40)), "ok": 0}],
                 "temps": [{"name": "Inlet Temp", "celsius": 22, "ok": 0}, {"name": "Exhaust Temp", "celsius": 34, "ok": 0}]},
        "disk_health": {"time": now - 140,
                        "controllers": [{"model": "PERC H330 Adapter", "ok": 0}],
                        "volumes": [{"id": "0", "name": "system", "raid": "RAID1", "size": "465 GB", "state": "Optimal", "ok": 0}],
                        "drives": [{"slot": sl, "model": m, "size": sz, "media": med, "interface": "SATA",
                                    "temp_c": 30 if med == "SSD" else 35, "state": "Online", "ok": 0} for sl, m, sz, med in DRIVES]},
        "alerts": [{"key": "disk:/mnt/backup", "level": "warn", "since": now - 3 * 3600 - 600,
                    "message": "Disk /mnt/backup 92% full (limit 90%)", "value": 91.5, "limit": 90}],
    }


SPANS = {"1h": 3600, "6h": 6 * 3600, "24h": 86400, "7d": 7 * 86400, "30d": 30 * 86400, "1y": 365 * 86400}


DRIVES = [  # a PERC with eight bays: four SSDs in front, four warmer hard disks behind
    ("32:%d" % i, m, sz, med) for i, (m, sz, med) in enumerate(
        [("MZ7LH960HAJR", "893.75 GB", "SSD")] * 4 + [("ST4000NM0035", "3.637 TB", "HDD")] * 4)]


def history(span, points):
    """Fake history shaped like the server's: each point is the average of SUB readings,
    and temperatures and CPU also carry the lowest and highest reading ("bands")."""
    secs = SPANS.get(span, 86400)
    rnd = random.Random(7 + secs)
    now = int(time.time())
    points = max(60, min(600, points))
    step = secs // points
    SUB = 8
    times = [now - secs + i * step for i in range(points)]
    subs = [t + j * step / SUB for t in times for j in range(SUB)]
    day = 86400.0

    def daily(t, lo, hi, peak_hour=20):
        h = ((t % day) / 3600.0 - peak_hour) / 24.0 * 2 * math.pi
        return lo + (hi - lo) * (0.5 + 0.5 * math.cos(h))

    # Short bursts of work: a few minutes each, more of them in the evening.
    bursts = [now - secs + rnd.uniform(0, secs) for _ in range(int(40 * secs / 86400))]
    bursts += [now - secs + rnd.uniform(0, secs) for _ in range(int(25 * secs / 86400))
               if rnd.random() < 0.5]

    def burst(t, width=240):
        return max([math.exp(-((t - b) / width) ** 2) for b in bursts] or [0])

    raw = {
        "cpu": lambda t, i: daily(t, 8, 38) + rnd.uniform(-4, 6) + 55 * burst(t),
        "gpu0": lambda t, i: max(0, daily(t, -10, 70, 21) + rnd.uniform(-8, 8)),
        "mem": lambda t, i: 38 + 6 * math.sin(i / 40.0 / SUB) + rnd.uniform(-1, 1),
        "swap": lambda t, i: 7 + rnd.uniform(-0.3, 0.3),
        "gpu0_vram": lambda t, i: max(5, daily(t, 0, 60, 21) + rnd.uniform(-3, 3)),
        "load": lambda t, i: daily(t, 0.6, 3.4) + rnd.uniform(-.3, .3),
        "cpu_temp": lambda t, i: daily(t, 25, 29) + rnd.uniform(-1, 1) + 32 * burst(t, 180),
        "temp:coretemp/Package id 0": lambda t, i: daily(t, 25, 29) + rnd.uniform(-1, 1) + 32 * burst(t, 180),
        "temp:pch_skylake/temp1": lambda t, i: daily(t, 45, 47.5, 16) + rnd.uniform(-.4, .4),
        "temp:jc42/temp1": lambda t, i: daily(t, 24.5, 27.5) + rnd.uniform(-.3, .3) + 2 * burst(t, 300),
        "temp:jc42/temp1 #2": lambda t, i: daily(t, 24, 27) + rnd.uniform(-.3, .3) + 2 * burst(t, 300),
        "temp:jc42/temp1 #3": lambda t, i: daily(t, 23, 26) + rnd.uniform(-.3, .3) + 2 * burst(t, 300),
        "temp:jc42/temp1 #4": lambda t, i: daily(t, 22.5, 25.5) + rnd.uniform(-.3, .3) + 2 * burst(t, 300),
        "gpu0_temp": lambda t, i: daily(t, 41, 66, 21) + rnd.uniform(-1, 1),
        "net_rx": lambda t, i: max(0, daily(t, 0.2, 4.5, 21) * MB * rnd.uniform(.85, 1.15)),
        "net_tx": lambda t, i: max(0, daily(t, 0.5, 9, 21) * MB * rnd.uniform(.85, 1.15)),
        "io_read": lambda t, i: max(0, daily(t, 1, 22, 21) * MB * rnd.uniform(.8, 1.2)),
        "io_write": lambda t, i: max(0, (2 + (40 if (t % day) // 3600 == 3 else 0)) * MB * rnd.uniform(.8, 1.2)),
        "disk:/": lambda t, i: 24 + 0.5 * i / len(subs),
        "disk:/srv/media": lambda t, i: 66 + 2 * i / len(subs),
        "disk:/mnt/backup": lambda t, i: 88 + 3.5 * i / len(subs),
        "power": lambda t, i: daily(t, 120, 175) + rnd.uniform(-5, 5),
        "fan:Fan1": lambda t, i: daily(t, 2160, 2400) + rnd.uniform(-30, 30),
        "ipmi_temp:Inlet Temp": lambda t, i: daily(t, 20, 23, 15) + rnd.uniform(-.4, .4),
        "ipmi_temp:Exhaust Temp": lambda t, i: daily(t, 30, 37) + rnd.uniform(-.5, .5),
        "inst_cpu:plex": lambda t, i: max(0, daily(t, -5, 30, 21) + rnd.uniform(-3, 3)),
        "inst_cpu:home-assistant": lambda t, i: 4 + rnd.uniform(-1.5, 3),
        "inst_cpu:pihole": lambda t, i: 1 + rnd.uniform(-.5, .8),
        "inst_cpu:dev-desktop": lambda t, i: max(0, daily(t, -10, 25, 14) + rnd.uniform(-2, 2)),
        "inst_mem:plex": lambda t, i: daily(t, 1.2, 2.4, 21) * GB,
        "inst_mem:home-assistant": lambda t, i: 1.6 * GB + rnd.uniform(-1, 1) * 50 * MB,
        "inst_mem:pihole": lambda t, i: 180 * MB + rnd.uniform(-1, 1) * 5 * MB,
        "inst_mem:dev-desktop": lambda t, i: daily(t, 2.0, 3.9, 14) * GB,
    }
    for n, (slot, model, size, med) in enumerate(DRIVES):
        base = (28 + (n % 4) * 0.4) if med == "SSD" else (33 + (n % 4) * 0.5)
        raw["drive_temp:" + slot] = (lambda b: lambda t, i: round(daily(t, b, b + 2, 18) + rnd.uniform(-.3, .3)))(base)
    s, bands, stats = {}, {}, {}
    for k, fn in raw.items():
        vals = [fn(t, i) for i, t in enumerate(subs)]
        if k in ("cpu", "gpu0", "mem", "gpu0_vram"):
            vals = [max(0, min(100, v)) for v in vals]
        chunks = [vals[i * SUB:(i + 1) * SUB] for i in range(points)]
        s[k] = [round(sum(c) / SUB, 2) for c in chunks]
        if k in ("cpu", "cpu_temp") or k.startswith(("temp:", "drive_temp:", "ipmi_temp:")) or k.endswith("_temp"):
            bands[k] = {"lo": [round(min(c), 2) for c in chunks], "hi": [round(max(c), 2) for c in chunks]}
        stats[k] = {"max": round(max(vals), 2), "min": round(min(vals), 2), "avg": round(sum(vals) / len(vals), 2)}
    alerts = []
    if secs >= 6 * 3600:
        alerts.append({"key": "disk:/mnt/backup", "level": "warn", "message": "Disk /mnt/backup 92% full (limit 90%)", "started": now - 3 * 3600 - 600, "ended": None})
    if secs >= 86400:
        alerts.append({"key": "cpu", "level": "warn", "message": "CPU 93% busy (limit 90%)", "started": now - 15 * 3600, "ended": now - 15 * 3600 + 420})
    return {"version": 1, "host": HOST, "from": times[0], "to": now, "step": step, "recording_since": now - 200 * 86400,
            "times": times, "series": s, "bands": bands, "alerts": alerts, "stats": stats}


def backups():
    now = int(time.time())
    today3 = now - (now % 86400) + 9 * 3600  # 3 AM Central-ish
    if today3 > now:
        today3 -= 86400  # the newest nightly run is in the past
    six = now - (now % 21600)
    runs = lambda n, bad=(): [{"start": today3 - (k - 1) * 86400, "end": today3 - (k - 1) * 86400 + 1500 + 37 * k, "ok": k not in bad} for k in range(n, 0, -1)]
    return {"jobs": [
        {"name": "Nightly server backup", "result": "success", "schedule_text": "Every day at 3:00 AM",
         "last_start": today3, "last_end": today3 + 1620, "next_run": today3 + 86400, "count": 14, "expiry": "for 14 days",
         "targets": [{"path": "/mnt/backup/server", "size": 412 * GB, "disk_free": 154 * GB}], "runs": runs(30, (9,))},
        {"name": "Instances snapshot", "result": "success", "schedule_text": "Every 6 hours",
         "last_start": six, "last_end": six + 95, "next_run": six + 6 * 3600, "count": 28, "expiry": "for 7 days",
         "targets": [{"path": "default (zfs pool)", "size": 61 * GB}], "runs": runs(30)},
        {"name": "Photos to NAS", "result": "failed", "schedule_text": "Sundays at 1:00 AM",
         "last_start": today3 - 2 * 86400 - 7200, "last_end": today3 - 2 * 86400 - 7170, "next_run": today3 + 5 * 86400 - 7200,
         "targets": [{"path": "nas:/volume1/photos", "size": None}], "runs": runs(12, (1, 7)),
         "output": ["rsync: connect to host nas port 22: No route to host", "rsync error: error in socket IO (code 10)"]},
    ], "errors": []}


class Server(ThreadingMixIn, HTTPServer):
    daemon_threads = True
    allow_reuse_address = True


class H(BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def send(self, code, obj):
        b = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(b)))
        self.end_headers()
        self.wfile.write(b)

    def do_POST(self):
        self.send(200, {"ok": True})

    def do_GET(self):
        u = urlparse(self.path)
        q = parse_qs(u.query)
        if u.path in ("/", "/index.html"):
            with open(PAGE, "rb") as f:
                b = f.read()
            self.send_response(200)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(b)))
            self.end_headers()
            self.wfile.write(b)
        elif u.path == "/api/me":
            self.send(200, {"authed": True, "has_password": True, "host": HOST})
        elif u.path == "/api/now":
            self.send(200, live())
        elif u.path == "/api/history":
            self.send(200, history((q.get("span") or ["24h"])[0], int((q.get("points") or ["300"])[0])))
        elif u.path == "/api/backups":
            self.send(200, backups())
        elif u.path == "/api/network":
            self.send(200, network())
        elif u.path == "/api/security":
            with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "security.json")) as f:
                self.send(200, json.load(f))
        elif u.path in STATIC:
            name, ctype = STATIC[u.path]
            with open(os.path.join(os.path.dirname(PAGE), name), "rb") as f:
                b = f.read()
            self.send_response(200)
            self.send_header("Content-Type", ctype)
            self.send_header("Content-Length", str(len(b)))
            self.end_headers()
            self.wfile.write(b)
        elif u.path == "/api/live":
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.end_headers()
            n = 0
            try:
                while True:
                    n += 1
                    self.wfile.write(("data: %s\n\n" % json.dumps(live())).encode())
                    self.wfile.flush()
                    time.sleep(0.12 if n < WARMUP else STEP)
            except (BrokenPipeError, ConnectionResetError):
                pass
        else:
            self.send(404, {"error": "not found"})


STATIC = {
    "/manifest.webmanifest": ("manifest.webmanifest", "application/manifest+json"),
    "/sw.js": ("sw.js", "text/javascript"),
    "/favicon.svg": ("icons/icon-192.png", "image/png"),
    "/icons/icon-192.png": ("icons/icon-192.png", "image/png"),
    "/icons/icon-512.png": ("icons/icon-512.png", "image/png"),
    "/icons/icon-maskable-512.png": ("icons/icon-maskable-512.png", "image/png"),
    "/icons/apple-touch-icon.png": ("icons/apple-touch-icon.png", "image/png"),
}


def network():
    r = lambda lo, hi: int(random.uniform(lo, hi))
    return {
        "root": True, "conntrack": "ok", "connections_total": 5, "time_wait": 2, "loopback": 14, "forwarded_total": 2,
        "interfaces": [
            {"name": "eno1", "kind": "physical", "counted": True, "addresses": ["192.168.1.20/24"], "state": "up", "speed_mbps": 1000, "rx_bps": r(2e5, 3e6), "tx_bps": r(5e4, 6e5)},
            {"name": "incusbr0", "kind": "bridge", "counted": False, "addresses": ["10.42.0.1/24"], "state": "up", "rx_bps": r(1e4, 2e5), "tx_bps": r(1e5, 2e6)},
            {"name": "tap3f2a", "kind": "tap", "counted": False, "master": "incusbr0", "addresses": [], "state": "up", "rx_bps": r(1e3, 5e4), "tx_bps": r(1e3, 5e4)},
        ],
        "programs": [{"process": "plexmediaserver", "connections": 3, "rx_bps": r(1e4, 1e5), "tx_bps": r(1e6, 3e6)},
                     {"process": "sshd", "connections": 1, "rx_bps": r(100, 2000), "tx_bps": r(1000, 9000)}],
        "listening": [{"port": 22, "proto": "tcp", "process": "sshd", "address": "0.0.0.0"},
                      {"port": 8765, "proto": "tcp", "process": "python3", "address": "192.168.1.20"},
                      {"port": 32400, "proto": "tcp", "process": "plexmediaserver", "address": "0.0.0.0"}],
        "connections": [
            {"direction": "in", "remote": "192.168.1.50", "where": "lan", "lport": 22, "proto": "tcp", "process": "sshd", "user": "root", "rx_bps": r(100, 2000), "tx_bps": r(1000, 9000), "rx_bytes": 2.1 * MB, "tx_bytes": 48 * MB},
            {"direction": "in", "remote": "192.168.1.61", "where": "lan", "lport": 8765, "proto": "tcp", "process": "python3", "note": "this browser", "rx_bps": 300, "tx_bps": 4200, "rx_bytes": 90000, "tx_bytes": 3.1 * MB},
            {"direction": "out", "remote": "203.0.113.40", "name": "plex.tv", "where": "internet", "rport": 443, "proto": "tcp", "process": "plexmediaserver", "rx_bps": r(1e3, 1e4), "tx_bps": r(1e3, 1e4), "rx_bytes": 5 * MB, "tx_bytes": 1 * MB},
        ],
        "forwarded": [{"direction": "out", "instance": "pihole", "remote": "198.51.100.7", "where": "internet", "rport": 53, "proto": "udp", "rx_bps": 800, "tx_bps": 500}],
    }


STEP = 2.0
WARMUP = 0

if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=8765)
    ap.add_argument("--step", type=float, default=2.0, help="seconds between live readings")
    ap.add_argument("--warmup", type=int, default=0, help="send this many readings quickly first, to fill the live charts")
    a = ap.parse_args()
    STEP, WARMUP = a.step, a.warmup
    print("demo dashboard on http://127.0.0.1:%d/" % a.port)
    Server(("127.0.0.1", a.port), H).serve_forever()
