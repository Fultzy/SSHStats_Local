#!/usr/bin/env python3
"""Write made-up VM/container readings for the desktop app's Instances preview.

    python3 docs/demo/make_instances_demo.py docs/demo/demo-instances.jsonl

The build workflow runs this, then `ServerPerfApp.exe --preview-instances` draws the
Instances tab into PNGs. Snapshot times are relative to now, so run it just before.
"""
import datetime
import json
import math
import random
import sys
import time

GB = 1024 ** 3
MB = 1024 ** 2
now = time.time()
random.seed(7)


def iso(ago_s):
    return datetime.datetime.fromtimestamp(now - ago_s, datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def snaps(n, newest_h):
    return [{"name": "snap%d" % k, "created": iso((newest_h + 24 * (n - 1 - k)) * 3600), "auto": True} for k in range(n)]


DAILY = {"text": "Every day at 02:00", "schedule_raw": "0 2 * * *", "expiry": "7d", "paused": False}

BASE = [
    dict(name="apps", type="container", source="incus", status="running", image="Ubuntu resolute", ipv4="10.42.0.11",
         cpu=0.4, mem=702 * MB, mem_limit=4 * GB, disk=3.6 * GB, procs=70, snapshots=snaps(3, 20.8), snap_schedule=DAILY),
    dict(name="dev", type="container", source="incus", status="running", image="Ubuntu resolute", ipv4="10.42.0.12",
         cpu=0.2, mem=86 * MB, mem_limit=6 * GB, disk=5.0 * GB, procs=13, snapshots=snaps(3, 20.8), snap_schedule=DAILY),
    dict(name="ubuntu-desktop-2", type="vm", source="incus", status="running", image="Ubuntu noble", ipv4="10.42.0.20",
         cpu=0.6, mem=1.4 * GB, mem_limit=7.7 * GB, disk=6.3 * GB, procs=37, snapshots=snaps(2, 20.8), snap_schedule=DAILY,
         rdp_user="you", agent=True),
    dict(name="win11", type="vm", source="incus", status="running", image="", ipv4="10.42.0.34",
         cpu=3.3, mem=8 * GB, mem_limit=8 * GB, disk=28.9 * GB, procs=None, snapshots=snaps(1, 0.3), snap_schedule=DAILY,
         rdp_user="admin", os="windows", agent=False, reporter=False),
    dict(name="grafana", type="docker", source="docker", status="running", image="grafana/grafana", ipv4="",
         cpu=1.1, mem=251 * MB, mem_limit=0, disk=None, procs=14),
    dict(name="satisfactory", type="container", source="incus", status="stopped", image="Ubuntu noble", ipv4="",
         cpu=0, mem=0, mem_limit=0, disk=12 * GB, procs=None, snapshots=snaps(4, 30), limits={"cpu": "4", "memory": "12GiB"},
         snap_schedule=dict(DAILY, paused=True)),
]


def sample(t):
    insts = []
    for b in BASE:
        run = b["status"] == "running"
        wob = 1 + 0.35 * math.sin(t / 3.0 + len(b["name"])) + random.uniform(-0.15, 0.15)
        i = {
            "name": b["name"], "type": b["type"], "source": b["source"], "status": b["status"], "image": b["image"],
            "ipv4": b["ipv4"], "cpu_percent": round(b["cpu"] * wob, 2) if run else 0,
            "mem_used_bytes": int(b["mem"]), "mem_limit_bytes": int(b["mem_limit"]),
            "rx_bps": int(random.uniform(200, 9000)) if run else 0, "tx_bps": int(random.uniform(100, 4000)) if run else 0,
            "snapshots": b.get("snapshots", []),
        }
        for k in ("rdp_user", "os", "agent", "reporter", "snap_schedule", "limits"):
            if k in b:
                i[k] = b[k]
        if b["disk"] is not None:
            i["disk_used_bytes"] = int(b["disk"])
        if b["procs"] is not None:
            i["processes"] = b["procs"]
        insts.append(i)
    return {"version": 1, "host": "homelab", "time": int(now - (60 - t) * 2), "instances": insts}


with open(sys.argv[1] if len(sys.argv) > 1 else "demo-instances.jsonl", "w") as f:
    for t in range(60):
        f.write(json.dumps(sample(t)) + "\n")
