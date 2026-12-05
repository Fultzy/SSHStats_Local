#!/usr/bin/env python3
"""serverstat.py - report this Linux machine's health as JSON.

No dependencies beyond Python 3.6+ standard library. Reads /proc and /sys,
and calls nvidia-smi if it is installed.

  serverstat.py                 one JSON snapshot (CPU % sampled over 0.5 s)
  serverstat.py --stream -i 2   one JSON line every 2 s until stopped
  serverstat.py --text          one human-readable snapshot
  serverstat.py --record        keep sampling into a history database (run as a service)
  serverstat.py --history 24h   JSON history for the last 24 hours (1h, 6h, 7d, 30d, 1y ...)
"""
import argparse
import fnmatch
import json
import os
import shutil
import socket
import sqlite3
import subprocess
import sys
import threading
import time

VERSION = 1

# Filesystems worth reporting; everything else (proc, tmpfs, overlay, snap
# squashfs, ...) is skipped.
REAL_FS = {
    "ext2", "ext3", "ext4", "xfs", "btrfs", "zfs", "f2fs", "jfs", "reiserfs",
    "vfat", "exfat", "ntfs", "ntfs3", "fuseblk", "nfs", "nfs4", "cifs", "smb3",
}


def read(path, default=None):
    try:
        with open(path) as f:
            return f.read().strip()
    except (OSError, ValueError):
        return default


def read_int(path, default=None):
    v = read(path)
    try:
        return int(v)
    except (TypeError, ValueError):
        return default


# ---------------------------------------------------------------- CPU
def cpu_times():
    """Return {'cpu': (busy, total), 'cpu0': (...), ...} from /proc/stat."""
    out = {}
    for line in (read("/proc/stat", "") or "").splitlines():
        if not line.startswith("cpu"):
            continue
        parts = line.split()
        vals = [int(x) for x in parts[1:]]
        idle = vals[3] + (vals[4] if len(vals) > 4 else 0)  # idle + iowait
        total = sum(vals[:8])  # exclude guest (already counted in user)
        out[parts[0]] = (total - idle, total)
    return out


def cpu_percent(prev, cur):
    res = {}
    for k, (busy, total) in cur.items():
        if k in prev:
            db, dt = busy - prev[k][0], total - prev[k][1]
            res[k] = round(100.0 * db / dt, 1) if dt > 0 else 0.0
    return res


def cpu_freq_mhz():
    freqs = []
    base = "/sys/devices/system/cpu"
    try:
        for name in os.listdir(base):
            if name.startswith("cpu") and name[3:].isdigit():
                f = read_int(os.path.join(base, name, "cpufreq/scaling_cur_freq"))
                if f:
                    freqs.append(f / 1000.0)
    except OSError:
        pass
    if not freqs:  # fall back to /proc/cpuinfo
        for line in (read("/proc/cpuinfo", "") or "").splitlines():
            if line.lower().startswith("cpu mhz"):
                try:
                    freqs.append(float(line.split(":")[1]))
                except ValueError:
                    pass
    return round(sum(freqs) / len(freqs)) if freqs else None


def cpu_model():
    for line in (read("/proc/cpuinfo", "") or "").splitlines():
        if line.startswith("model name"):
            return line.split(":", 1)[1].strip()
    return None


def cpu_section(prev, cur):
    pct = cpu_percent(prev, cur)
    cores = sorted((k for k in pct if k != "cpu"), key=lambda k: int(k[3:]))
    load = None
    try:
        load = [round(x, 2) for x in os.getloadavg()]
    except OSError:
        pass
    return {
        "model": cpu_model(),
        "usage_percent": pct.get("cpu"),
        "per_core_percent": [pct[k] for k in cores],
        "freq_mhz": cpu_freq_mhz(),
        "load_avg": load,
        "count": os.cpu_count(),
    }


# ---------------------------------------------------------------- memory
def memory_section():
    info = {}
    for line in (read("/proc/meminfo", "") or "").splitlines():
        k, _, v = line.partition(":")
        try:
            info[k] = int(v.split()[0]) * 1024
        except (ValueError, IndexError):
            pass
    total = info.get("MemTotal", 0)
    avail = info.get("MemAvailable", info.get("MemFree", 0))
    stotal = info.get("SwapTotal", 0)
    sfree = info.get("SwapFree", 0)
    return {
        "total_bytes": total,
        "used_bytes": total - avail,
        "available_bytes": avail,
        "cached_bytes": info.get("Cached", 0) + info.get("Buffers", 0),
        "used_percent": round(100.0 * (total - avail) / total, 1) if total else None,
        "swap_total_bytes": stotal,
        "swap_used_bytes": stotal - sfree,
        "swap_used_percent": round(100.0 * (stotal - sfree) / stotal, 1) if stotal else 0.0,
    }


# ---------------------------------------------------------------- temps
def temps_section():
    """All hwmon temperature sensors, e.g. coretemp, k10temp, nvme, acpitz."""
    sensors = []
    base = "/sys/class/hwmon"
    try:
        hwmons = sorted(os.listdir(base))
    except OSError:
        hwmons = []
    for hw in hwmons:
        d = os.path.join(base, hw)
        chip = read(os.path.join(d, "name"), hw)
        try:
            files = sorted(os.listdir(d))
        except OSError:
            continue
        for fn in files:
            if not (fn.startswith("temp") and fn.endswith("_input")):
                continue
            idx = fn[len("temp"):-len("_input")]
            v = read_int(os.path.join(d, fn))
            if v is None:
                continue
            label = read(os.path.join(d, "temp%s_label" % idx), "temp" + idx)
            crit = read_int(os.path.join(d, "temp%s_crit" % idx))
            high = read_int(os.path.join(d, "temp%s_max" % idx))
            sensors.append({
                "chip": chip,
                "label": label,
                "celsius": round(v / 1000.0, 1),
                "high": round(high / 1000.0, 1) if high else None,
                "critical": round(crit / 1000.0, 1) if crit else None,
            })
    if not sensors:  # some VMs and boards only expose thermal zones
        base = "/sys/class/thermal"
        try:
            zones = sorted(z for z in os.listdir(base) if z.startswith("thermal_zone"))
        except OSError:
            zones = []
        for z in zones:
            v = read_int(os.path.join(base, z, "temp"))
            if v is not None:
                sensors.append({"chip": read(os.path.join(base, z, "type"), z),
                                "label": z, "celsius": round(v / 1000.0, 1),
                                "high": None, "critical": None})
    cpu_t = [s["celsius"] for s in sensors
             if s["chip"] in ("coretemp", "k10temp", "zenpower", "cpu_thermal")
             and s["label"].lower().startswith(("package", "tctl", "tdie", "cpu", "temp1"))]
    return {"cpu_celsius": max(cpu_t) if cpu_t else None, "sensors": sensors}


# ---------------------------------------------------------------- GPU
def nvidia_gpus():
    exe = shutil.which("nvidia-smi")
    if not exe:
        return []
    fields = ["index", "name", "utilization.gpu", "utilization.memory",
              "memory.used", "memory.total", "temperature.gpu", "power.draw",
              "power.limit", "fan.speed", "clocks.sm"]
    try:
        out = subprocess.run(
            [exe, "--query-gpu=" + ",".join(fields), "--format=csv,noheader,nounits"],
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            universal_newlines=True, timeout=5).stdout
    except (OSError, subprocess.SubprocessError):
        return []

    def num(s):
        try:
            return float(s)
        except ValueError:
            return None  # "[N/A]", "[Not Supported]"

    gpus = []
    for line in out.strip().splitlines():
        p = [x.strip() for x in line.split(",")]
        if len(p) != len(fields):
            continue
        mu, mt = num(p[4]), num(p[5])
        gpus.append({
            "vendor": "nvidia", "index": int(p[0]), "name": p[1],
            "usage_percent": num(p[2]), "mem_busy_percent": num(p[3]),
            "mem_used_bytes": int(mu * 1048576) if mu is not None else None,
            "mem_total_bytes": int(mt * 1048576) if mt is not None else None,
            "celsius": num(p[6]), "power_watts": num(p[7]),
            "power_limit_watts": num(p[8]), "fan_percent": num(p[9]),
            "clock_mhz": num(p[10]),
        })
    return gpus


def amd_gpus():
    """AMD GPUs through the amdgpu driver's sysfs files (no ROCm needed)."""
    gpus = []
    base = "/sys/class/drm"
    try:
        cards = sorted(c for c in os.listdir(base) if c.startswith("card") and c[4:].isdigit())
    except OSError:
        return gpus
    for c in cards:
        dev = os.path.join(base, c, "device")
        if read(os.path.join(dev, "vendor")) != "0x1002":
            continue
        busy = read_int(os.path.join(dev, "gpu_busy_percent"))
        mu = read_int(os.path.join(dev, "mem_info_vram_used"))
        mt = read_int(os.path.join(dev, "mem_info_vram_total"))
        temp = power = None
        hw = os.path.join(dev, "hwmon")
        try:
            for h in os.listdir(hw):
                t = read_int(os.path.join(hw, h, "temp1_input"))
                if t is not None:
                    temp = round(t / 1000.0, 1)
                pw = read_int(os.path.join(hw, h, "power1_average")) or \
                    read_int(os.path.join(hw, h, "power1_input"))
                if pw is not None:
                    power = round(pw / 1e6, 1)
        except OSError:
            pass
        gpus.append({
            "vendor": "amd", "index": int(c[4:]),
            "name": read(os.path.join(dev, "product_name")) or "AMD GPU " + c,
            "usage_percent": busy, "mem_busy_percent": None,
            "mem_used_bytes": mu, "mem_total_bytes": mt, "celsius": temp,
            "power_watts": power, "power_limit_watts": None,
            "fan_percent": None, "clock_mhz": None,
        })
    return gpus


def gpu_section():
    return nvidia_gpus() + amd_gpus()


# ---------------------------------------------------------------- disks
def unescape_mount(s):
    return s.replace("\\040", " ").replace("\\011", "\t").replace("\\134", "\\")


def disks_section():
    disks, seen = [], set()
    for line in (read("/proc/mounts", "") or "").splitlines():
        p = line.split()
        if len(p) < 3 or p[2] not in REAL_FS:
            continue
        dev, mnt, fs = p[0], unescape_mount(p[1]), p[2]
        if dev in seen and fs != "btrfs":  # bind mounts of the same device
            continue
        seen.add(dev)
        try:
            st = os.statvfs(mnt)
        except OSError:
            continue
        total = st.f_blocks * st.f_frsize
        if total == 0:
            continue
        free = st.f_bavail * st.f_frsize
        used = total - st.f_bfree * st.f_frsize
        disks.append({
            "device": dev, "mount": mnt, "fs": fs,
            "total_bytes": total, "used_bytes": used, "free_bytes": free,
            # same formula df uses
            "used_percent": round(100.0 * used / (used + free), 1) if used + free else 0.0,
        })
    return disks


def diskio_counters():
    """{device: (read_bytes, write_bytes)} for whole physical disks."""
    out = {}
    for line in (read("/proc/diskstats", "") or "").splitlines():
        p = line.split()
        if len(p) < 10:
            continue
        name = p[2]
        if name.startswith(("loop", "ram", "zram", "dm-", "sr", "fd")):
            continue
        if not os.path.exists("/sys/block/" + name):  # skip partitions
            continue
        out[name] = (int(p[5]) * 512, int(p[9]) * 512)
    return out


def net_counters():
    out = {}
    for line in (read("/proc/net/dev", "") or "").splitlines()[2:]:
        name, _, rest = line.partition(":")
        name = name.strip()
        if name == "lo" or name.startswith(("veth", "docker", "br-", "virbr")):
            continue
        p = rest.split()
        if len(p) >= 9:
            out[name] = (int(p[0]), int(p[8]))
    return out


def rates(prev, cur, dt, keys):
    res = []
    for name, vals in sorted(cur.items()):
        if name in prev and dt > 0:
            d = {"name": name}
            for k, a, b in zip(keys, prev[name], vals):
                d[k] = max(0, int((b - a) / dt))
            res.append(d)
    return res


# ---------------------------------------------------------------- VMs and containers
# Incus (and LXD-compatible "incus list" output) and Docker, if installed and
# this user may use them. Asking them takes a moment, so a background thread
# polls every few seconds and the samples carry its latest answer.
SIZE_UNITS = {"": 1, "b": 1, "k": 1e3, "kb": 1e3, "m": 1e6, "mb": 1e6, "g": 1e9, "gb": 1e9,
              "t": 1e12, "tb": 1e12, "kib": 1024.0, "mib": 1024.0 ** 2, "gib": 1024.0 ** 3,
              "tib": 1024.0 ** 4}


def parse_size(s):
    """'4GiB' -> 4294967296, '12.5MB' -> 12500000, '1.2kB' -> 1200. None if unknown."""
    if s is None:
        return None
    s = str(s).strip().lower().replace(" ", "")
    i = 0
    while i < len(s) and (s[i].isdigit() or s[i] == "."):
        i += 1
    try:
        return float(s[:i]) * SIZE_UNITS[s[i:]]
    except (ValueError, KeyError):
        return None


def run_json(args, timeout=20):
    """Run a command; returns (stdout, error message)."""
    try:
        p = subprocess.run(args, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                           universal_newlines=True, timeout=timeout)
    except (OSError, subprocess.SubprocessError) as e:
        return None, "%s: %s" % (args[0], e)
    if p.returncode != 0:
        err = (p.stderr or "").strip().splitlines()
        return None, "%s: %s" % (args[0], err[-1] if err else "exit code %d" % p.returncode)
    return p.stdout, None


def incus_instances():
    exe = shutil.which("incus")
    if not exe:
        return [], None
    out, err = run_json([exe, "list", "--all-projects", "--format", "json"])
    if err and "all-projects" in err:
        out, err = run_json([exe, "list", "--format", "json"])
    if err:
        if "permission denied" in err.lower() or "socket" in err.lower():
            err += " (add this user to the incus-admin group: sudo usermod -aG incus-admin $USER)"
        return [], err
    try:
        data = json.loads(out or "[]")
    except ValueError as e:
        return [], "incus: bad JSON (%s)" % e
    res = []
    ncpu = os.cpu_count() or 1
    for inst in data if isinstance(data, list) else []:
        st = inst.get("state") or {}
        cfg = inst.get("expanded_config") or inst.get("config") or {}
        mem = st.get("memory") or {}
        net = st.get("network") or {}
        rx = tx = 0
        ipv4 = None
        for ifname, nic in net.items():
            if ifname == "lo" or not isinstance(nic, dict):
                continue
            c = nic.get("counters") or {}
            rx += c.get("bytes_received") or 0
            tx += c.get("bytes_sent") or 0
            for a in nic.get("addresses") or []:
                if ipv4 is None and a.get("family") == "inet" and a.get("scope") == "global":
                    ipv4 = a.get("address")
        disk = 0
        for d in (st.get("disk") or {}).values():
            if isinstance(d, dict):
                disk += d.get("usage") or 0
        limit = mem.get("total") or None
        lm = cfg.get("limits.memory")
        if not limit and lm:
            if lm.endswith("%"):
                try:
                    limit = float(lm[:-1]) / 100 * memory_section()["total_bytes"]
                except ValueError:
                    limit = None
            else:
                limit = parse_size(lm)
        cores = cfg.get("limits.cpu")
        try:
            cores = int(cores) if cores and "-" not in cores and "," not in cores else None
        except ValueError:
            cores = None
        status = (inst.get("status") or st.get("status") or "unknown").lower()
        project = inst.get("project")
        name = inst.get("name") or "?"
        res.append({
            "source": "incus",
            "name": name if not project or project == "default" else "%s/%s" % (project, name),
            "type": "vm" if inst.get("type") == "virtual-machine" else "container",
            "status": status,
            "image": (cfg.get("image.os") or "") + (" " + cfg.get("image.release") if cfg.get("image.release") else ""),
            "cpu_limit": cores or ncpu,
            "mem_used_bytes": mem.get("usage") if status == "running" else None,
            "mem_limit_bytes": int(limit) if limit else None,
            "disk_used_bytes": disk or None,
            "processes": st.get("processes") if status == "running" else None,
            "ipv4": ipv4,
            "_cpu_ns": (st.get("cpu") or {}).get("usage"),
            "_rx": rx, "_tx": tx,
        })
    return res, None


def docker_instances():
    exe = shutil.which("docker")
    if not exe:
        return [], None
    out, err = run_json([exe, "ps", "-a", "--format", "{{json .}}"])
    if err:
        if "permission denied" in err.lower():
            return [], err + " (add this user to the docker group: sudo usermod -aG docker $USER)"
        return [], None   # docker installed but its daemon isn't running: nothing to show
    items = {}
    for line in (out or "").splitlines():
        try:
            c = json.loads(line)
        except ValueError:
            continue
        name = c.get("Names") or c.get("ID") or "?"
        items[name] = {
            "source": "docker", "name": name, "type": "docker",
            "status": (c.get("State") or "unknown").lower(), "image": c.get("Image") or "",
            "cpu_limit": os.cpu_count() or 1, "mem_used_bytes": None, "mem_limit_bytes": None,
            "disk_used_bytes": None, "processes": None, "ipv4": None,
            "cpu_percent": None, "_rx": None, "_tx": None,
        }
    if any(i["status"] == "running" for i in items.values()):
        out, err2 = run_json([exe, "stats", "--no-stream", "--format", "{{json .}}"], timeout=30)
        for line in (out or "").splitlines():
            try:
                c = json.loads(line)
            except ValueError:
                continue
            i = items.get(c.get("Name"))
            if not i:
                continue
            try:
                # docker: 100% = one core; we report percent of the whole host.
                i["cpu_percent"] = round(float(c.get("CPUPerc", "0").rstrip("%")) / (os.cpu_count() or 1), 1)
            except ValueError:
                pass
            used, _, lim = (c.get("MemUsage") or "").partition("/")
            i["mem_used_bytes"] = parse_size(used)
            i["mem_limit_bytes"] = parse_size(lim)
            rx, _, tx = (c.get("NetIO") or "").partition("/")
            i["_rx"], i["_tx"] = parse_size(rx), parse_size(tx)
            try:
                i["processes"] = int(c.get("PIDs"))
            except (TypeError, ValueError):
                pass
    return list(items.values()), None


class InstanceWatcher:
    """Polls Incus and Docker in the background; rates come from successive polls."""

    def __init__(self, period=5.0):
        self.period = period
        self.items, self.errors = [], []
        self.prev = {}      # key -> (time, cpu_ns, rx, tx)
        self.lock = threading.Lock()
        self.enabled = bool(shutil.which("incus") or shutil.which("docker"))

    def start(self):
        if not self.enabled:
            return self
        t = threading.Thread(target=self.loop, name="instances")
        t.daemon = True
        t.start()
        return self

    def loop(self):
        while True:
            start = time.time()
            try:
                self.poll()
            except Exception as e:  # keep the main report going no matter what
                with self.lock:
                    self.errors = ["instances: %s" % e]
            time.sleep(max(1.0, self.period - (time.time() - start)))

    def poll(self):
        now = time.time()
        items, errors = [], []
        for fn in (incus_instances, docker_instances):
            got, err = fn()
            items += got
            if err:
                errors.append(err)
        ncpu = os.cpu_count() or 1
        prev = {}
        for i in items:
            key = i["source"] + ":" + i["name"]
            cpu_ns, rx, tx = i.pop("_cpu_ns", None), i.pop("_rx", None), i.pop("_tx", None)
            p = self.prev.get(key)
            if "cpu_percent" not in i:
                i["cpu_percent"] = None
                if p and cpu_ns is not None and p[1] is not None and now > p[0]:
                    i["cpu_percent"] = round(max(0.0, (cpu_ns - p[1]) / 1e9 / (now - p[0]) / ncpu * 100), 1)
            i["rx_bps"] = i["tx_bps"] = None
            if p and rx is not None and p[2] is not None and now > p[0]:
                i["rx_bps"] = max(0, int((rx - p[2]) / (now - p[0])))
                i["tx_bps"] = max(0, int((tx - p[3]) / (now - p[0])))
            if i["status"] != "running":
                i["cpu_percent"] = i["rx_bps"] = i["tx_bps"] = None
            prev[key] = (now, cpu_ns, rx, tx)
        items.sort(key=lambda i: (i["status"] != "running", i["source"], i["name"]))
        with self.lock:
            self.prev = prev
            self.items, self.errors = items, errors

    def snapshot(self):
        with self.lock:
            return [dict(i) for i in self.items], list(self.errors)


# ---------------------------------------------------------------- top level
def uptime_seconds():
    v = read("/proc/uptime")
    return int(float(v.split()[0])) if v else None


class Sampler:
    def __init__(self, instances=None):
        self.instances = instances   # an InstanceWatcher, or None
        self.t = time.time()
        self.cpu = cpu_times()
        self.io = diskio_counters()
        self.net = net_counters()

    def sample(self):
        now = time.time()
        cpu, io, net = cpu_times(), diskio_counters(), net_counters()
        dt = now - self.t
        report = {
            "version": VERSION,
            "host": socket.gethostname(),
            "time": int(now),
            "uptime_seconds": uptime_seconds(),
            "cpu": cpu_section(self.cpu, cpu),
            "memory": memory_section(),
            "temps": temps_section(),
            "gpus": gpu_section(),
            "disks": disks_section(),
            "disk_io": rates(self.io, io, dt, ("read_bps", "write_bps")),
            "network": rates(self.net, net, dt, ("rx_bps", "tx_bps")),
        }
        if self.instances is not None and self.instances.enabled:
            # Only present when Incus or Docker is installed (older viewers ignore it).
            report["instances"], report["instance_errors"] = self.instances.snapshot()
        self.t, self.cpu, self.io, self.net = now, cpu, io, net
        return report


# ---------------------------------------------------------------- history
# The recorder (--record) keeps a small SQLite database on the server:
#   samples  one row per interval, kept RAW_DAYS days
#   rollup   one row per ROLLUP seconds with [avg, min, max] of each value,
#            kept ROLLUP_DAYS days
# Each row's data is a flat JSON object of numbers, keyed like "cpu",
# "mem", "disk:/mnt/bulk", "temp:coretemp/Package id 0".
DEFAULT_DB = os.path.expanduser("~/serverperf/history.db")
RAW_DAYS = 7
ROLLUP = 300
ROLLUP_DAYS = 400
RECORD_INTERVAL = 15


def summarize(r):
    """Flatten a full report into the numbers worth keeping."""
    out = {}

    def put(k, v):
        if isinstance(v, (int, float)) and not isinstance(v, bool):
            out[k] = round(float(v), 2)

    c, m, t = r["cpu"], r["memory"], r["temps"]
    put("cpu", c.get("usage_percent"))
    if c.get("load_avg"):
        put("load", c["load_avg"][0])
    put("cpu_temp", t.get("cpu_celsius"))
    put("mem", m.get("used_percent"))
    put("mem_used", m.get("used_bytes"))
    if m.get("swap_total_bytes"):
        put("swap", m.get("swap_used_percent"))
    for g in r["gpus"]:
        i = g["index"]
        put("gpu%d" % i, g.get("usage_percent"))
        put("gpu%d_temp" % i, g.get("celsius"))
        if g.get("mem_total_bytes") and g.get("mem_used_bytes") is not None:
            put("gpu%d_vram" % i, 100.0 * g["mem_used_bytes"] / g["mem_total_bytes"])
    for d in r["disks"]:
        put("disk:" + d["mount"], d["used_percent"])
        put("disk_free:" + d["mount"], d["free_bytes"])
    for s in t["sensors"]:
        k = "temp:%s/%s" % (s["chip"], s["label"])
        n = 2
        while k in out:  # several chips with the same name (RAM DIMMs: jc42 temp1)
            k = "temp:%s/%s #%d" % (s["chip"], s["label"], n)
            n += 1
        put(k, s["celsius"])
    for i in r.get("instances") or []:
        if i.get("status") == "running":
            put("inst_cpu:" + i["name"], i.get("cpu_percent"))
            put("inst_mem:" + i["name"], i.get("mem_used_bytes"))
    if r.get("instances") is not None:
        put("inst_running", sum(1 for i in r["instances"] if i.get("status") == "running"))
    put("io_read", sum(x["read_bps"] for x in r["disk_io"]))
    put("io_write", sum(x["write_bps"] for x in r["disk_io"]))
    put("net_rx", sum(x["rx_bps"] for x in r["network"]))
    put("net_tx", sum(x["tx_bps"] for x in r["network"]))
    return out


def open_db(path, create=False):
    if not create and not os.path.exists(path):
        return None
    d = os.path.dirname(path)
    if d:
        os.makedirs(d, exist_ok=True)
    db = sqlite3.connect(path, timeout=10)
    db.execute("PRAGMA journal_mode=WAL")
    db.execute("CREATE TABLE IF NOT EXISTS samples (t INTEGER PRIMARY KEY, data TEXT NOT NULL)")
    db.execute("CREATE TABLE IF NOT EXISTS rollup (t INTEGER PRIMARY KEY, data TEXT NOT NULL)")
    db.execute("CREATE TABLE IF NOT EXISTS alerts (id INTEGER PRIMARY KEY, key TEXT NOT NULL, level TEXT NOT NULL,"
               " message TEXT NOT NULL, started INTEGER NOT NULL, ended INTEGER)")
    db.commit()
    return db


def roll_up(db, now):
    """Fold finished ROLLUP-second buckets of raw samples into the rollup table."""
    row = db.execute("SELECT MAX(t) FROM rollup").fetchone()
    if row[0] is not None:
        start = row[0] + ROLLUP
    else:
        row = db.execute("SELECT MIN(t) FROM samples").fetchone()
        if row[0] is None:
            return
        start = row[0] // ROLLUP * ROLLUP
    end = int(now) // ROLLUP * ROLLUP  # current bucket is not finished yet
    if end <= start:
        return
    buckets = {}
    for t, data in db.execute("SELECT t, data FROM samples WHERE t >= ? AND t < ?", (start, end)):
        b = buckets.setdefault(t // ROLLUP * ROLLUP, {})
        for k, v in json.loads(data).items():
            b.setdefault(k, []).append(v)
    for bt, vals in sorted(buckets.items()):
        agg = {k: [round(sum(v) / len(v), 2), min(v), max(v)] for k, v in vals.items()}
        db.execute("INSERT OR REPLACE INTO rollup VALUES (?, ?)", (bt, json.dumps(agg, separators=(",", ":"))))
    db.commit()


def prune(db, now):
    db.execute("DELETE FROM samples WHERE t < ?", (int(now - RAW_DAYS * 86400),))
    db.execute("DELETE FROM rollup WHERE t < ?", (int(now - ROLLUP_DAYS * 86400),))
    db.execute("DELETE FROM alerts WHERE started < ?", (int(now - ROLLUP_DAYS * 86400),))
    db.commit()


def record(interval, path, alerts_path=None):
    """Sample forever into the history database, logging alerts as they start and clear."""
    db = open_db(path, create=True)
    # Alerts left open by a previous run (stopped, rebooted) end now.
    db.execute("UPDATE alerts SET ended = ? WHERE ended IS NULL", (int(time.time()),))
    db.commit()
    engine = AlertEngine(alerts_path or DEFAULT_ALERTS_FILE)
    s = Sampler(InstanceWatcher(max(5.0, interval)).start())
    time.sleep(min(interval, 1.0))
    try:
        record_loop(db, engine, s, interval)
    finally:
        # Stopped (service stop, shutdown): alerts can't be watched any more.
        try:
            db.execute("UPDATE alerts SET ended = ? WHERE ended IS NULL", (int(time.time()),))
            db.commit()
        except sqlite3.Error:
            pass


def record_loop(db, engine, s, interval):
    last_prune = 0
    while True:
        start = time.time()
        r = s.sample()
        summ = summarize(r)
        try:
            db.execute("INSERT OR REPLACE INTO samples VALUES (?, ?)",
                       (r["time"], json.dumps(summ, separators=(",", ":"))))
            db.commit()
            _, events = engine.update(summ, start)
            if events:
                log_alert_events(db, events)
            roll_up(db, start)
            if start - last_prune > 3600:
                prune(db, start)
                last_prune = start
        except sqlite3.Error as e:
            sys.stderr.write("serverstat: database error: %s\n" % e)
        time.sleep(max(0.0, interval - (time.time() - start)))


def parse_span(s):
    units = {"s": 1, "m": 60, "h": 3600, "d": 86400, "w": 604800, "y": 31536000}
    s = s.strip().lower()
    if s and s[-1] in units:
        return int(float(s[:-1]) * units[s[-1]])
    return int(float(s))


def history(path, span, points=120, keys=None):
    """Return {"from","to","step","times","series","stats"} for the last span seconds."""
    db = open_db(path)
    if db is None:
        return {"error": "no history yet: the recorder is not installed or has not run (%s)" % path}
    now = int(time.time())
    frm = now - span
    points = max(2, min(2000, points))
    use_raw = span <= 2 * 86400
    table = "samples" if use_raw else "rollup"
    # No point finer than the data itself (one reading per 15 s by default,
    # one rollup per 5 min), or charts come out as isolated spikes.
    step = max(span // points, RECORD_INTERVAL if use_raw else ROLLUP, 1)
    points = max(2, span // step)
    times = [frm + i * step for i in range(points)]
    sums, counts, stats = {}, {}, {}
    for t, data in db.execute("SELECT t, data FROM %s WHERE t >= ? ORDER BY t" % table, (frm,)):
        i = min(points - 1, (t - frm) // step)
        for k, v in json.loads(data).items():
            if keys and not any(k == p or k.startswith(p + ":") for p in keys):
                continue
            avg, lo, hi = (v, v, v) if use_raw else v
            if k not in sums:
                sums[k], counts[k] = [0.0] * points, [0] * points
                stats[k] = [hi, lo, 0.0, 0]  # max, min, sum, n
            sums[k][i] += avg
            counts[k][i] += 1
            st = stats[k]
            st[0], st[1] = max(st[0], hi), min(st[1], lo)
            st[2] += avg
            st[3] += 1
    series = {k: [round(s / c, 2) if c else None for s, c in zip(sums[k], counts[k])] for k in sums}
    first = db.execute("SELECT MIN(t) FROM %s" % table).fetchone()[0]
    alerts = []
    try:
        for key, level, msg, a, b in db.execute(
                "SELECT key, level, message, started, ended FROM alerts"
                " WHERE ended IS NULL OR ended >= ? ORDER BY started", (frm,)):
            alerts.append({"key": key, "level": level, "message": msg, "started": a, "ended": b})
    except sqlite3.Error:
        pass  # database made before alerts existed and opened read-only
    db.close()
    return {
        "version": VERSION,
        "host": socket.gethostname(),
        "from": frm, "to": now, "step": step,
        "recording_since": first,
        "times": times,
        "series": series,
        "alerts": alerts,
        "stats": {k: {"max": round(v[0], 2), "min": round(v[1], 2), "avg": round(v[2] / v[3], 2)} for k, v in stats.items()},
    }


# ---------------------------------------------------------------- alerts
# Rules are checked against the same flat keys the history uses. A rule's
# metric may be a pattern ("disk:*"). A value past "warn" or "crit" for
# "for" seconds raises an alert; it clears once the value is back by more
# than "hysteresis". "direction": "below" flips the test (for free space).
# Override the defaults in ~/serverperf/alerts.json (see --alert-rules).

DEFAULT_ALERTS_FILE = os.path.expanduser("~/serverperf/alerts.json")
DEFAULT_RULES = [
    {"metric": "cpu_temp", "warn": 80, "crit": 90, "for": 30},
    {"metric": "temp:*", "exclude": ["temp:coretemp/*"], "warn": 80, "crit": 90, "for": 60},
    {"metric": "gpu?_temp", "warn": 80, "crit": 90, "for": 30},
    {"metric": "cpu", "warn": 95, "for": 300},
    {"metric": "mem", "warn": 90, "crit": 97, "for": 60},
    {"metric": "swap", "warn": 80, "for": 300},
    {"metric": "disk:*", "warn": 90, "crit": 95, "for": 0},
]


def load_rules(path):
    """Rules from path ({"rules": [...]} or a bare list), else the defaults."""
    try:
        with open(path) as f:
            data = json.load(f)
    except FileNotFoundError:
        return DEFAULT_RULES, None
    except (OSError, ValueError) as e:
        return DEFAULT_RULES, "could not read %s (%s), using default alert rules" % (path, e)
    rules = data.get("rules") if isinstance(data, dict) else data
    if not isinstance(rules, list):
        return DEFAULT_RULES, "%s has no \"rules\" list, using default alert rules" % path
    return [r for r in rules if isinstance(r, dict) and r.get("metric")], None


def metric_name(k):
    names = {"cpu": "CPU usage", "cpu_temp": "CPU temperature", "mem": "Memory",
             "swap": "Swap", "load": "Load"}
    if k in names:
        return names[k]
    if k.startswith("disk:"):
        return "Disk " + k[5:]
    if k.startswith("disk_free:"):
        return "Free space on " + k[10:]
    if k.startswith("temp:"):
        return k[5:].replace("/", " ") + " temperature"
    if k.startswith("gpu"):
        n, _, part = k[3:].partition("_")
        return "GPU%s %s" % (n, {"temp": "temperature", "vram": "VRAM", "": "usage"}.get(part, part))
    return k


def fmt_value(k, v):
    if k == "cpu_temp" or k.startswith("temp:") or k.endswith("_temp"):
        return "%.0f°C" % v
    if k.startswith("disk_free:") or k == "mem_used":
        return human(v)
    if k == "load":
        return "%.2f" % v
    return "%.0f%%" % v


class AlertEngine:
    def __init__(self, path=DEFAULT_ALERTS_FILE):
        self.path = path
        self.mtime = None
        self.rules = DEFAULT_RULES
        self.state = {}   # key -> {"pending": t, "level": str, "since": t, ...}
        self.reload()

    def reload(self):
        try:
            m = os.path.getmtime(self.path)
        except OSError:
            m = None
        if m == self.mtime:
            return
        self.mtime = m
        self.rules, err = load_rules(self.path)
        if err:
            sys.stderr.write("serverstat: %s\n" % err)

    def seed(self, db_path):
        """Pick up alerts the recorder has open, so a new viewer sees them at
        once instead of waiting out each rule's "for" time again."""
        try:
            if not os.path.exists(db_path):
                return
            db = sqlite3.connect("file:%s?mode=ro" % db_path, uri=True, timeout=5)
            rows = db.execute("SELECT key, started FROM alerts WHERE ended IS NULL").fetchall()
            db.close()
        except sqlite3.Error:
            return
        for k, started in rows:
            self.state[k] = {"pending": started, "since": started, "seeded": True}

    def rule_for(self, key):
        for r in self.rules:  # first matching rule wins
            if fnmatch.fnmatchcase(key, r["metric"]) and \
                    not any(fnmatch.fnmatchcase(key, x) for x in r.get("exclude", [])):
                return r
        return None

    def update(self, summ, now):
        """Check one summary. Returns (active alerts, events); events are the
        alerts that started, changed level or cleared on this call."""
        self.reload()
        events = []
        seen = set()
        for k, v in summ.items():
            r = self.rule_for(k)
            if r is None:
                continue
            seen.add(k)
            below = r.get("direction") == "below"
            st = self.state.get(k)
            held = st.get("level") if st else None

            def past(name):
                lim = r.get(name)
                if lim is None:
                    return False
                # An alert already at this level holds until the value is
                # clearly back (hysteresis), so it doesn't flap at the limit.
                if held == name or (held == "crit" and name == "warn"):
                    h = r.get("hysteresis")
                    h = float(h) if h is not None else (2.0 if abs(lim) < 1000 else abs(lim) * 0.02)
                    lim = lim + h if below else lim - h
                return v <= lim if below else v >= lim

            level = "crit" if past("crit") else "warn" if past("warn") else None
            if level is None:
                if st and st.get("level"):
                    events.append(dict(st["alert"], event="cleared", value=v, ended=now))
                self.state.pop(k, None)
                continue
            if st is None:
                st = self.state[k] = {"pending": now}
            st.setdefault("pending", now)
            if not st.get("seeded") and now - st["pending"] < float(r.get("for", 0)):
                continue
            lim = r.get(level)
            msg = "%s %s%s (%s %s)" % (metric_name(k), fmt_value(k, v), " full" if k.startswith("disk:") else "",
                                     "limit" if level == "warn" else "critical",
                                     fmt_value(k, lim) if lim is not None else "?")
            if st.get("level") != level:
                st["since"] = st.get("since") or now
                st["level"] = level
                st["alert"] = {"key": k, "level": level, "since": st["since"]}
                st["alert"].update(message=msg, value=v, limit=lim)
                events.append(dict(st["alert"], event="started" if held is None else "changed"))
            else:
                st["alert"].update(message=msg, value=v)
        for k in list(self.state):  # value disappeared (disk unmounted, ...)
            if k not in seen:
                st = self.state.pop(k)
                if st.get("level"):
                    events.append(dict(st["alert"], event="cleared", ended=now))
        active = [dict(st["alert"]) for st in self.state.values() if st.get("level")]
        active.sort(key=lambda a: (a["level"] != "crit", a["key"]))
        return active, events


def log_alert_events(db, events):
    for e in events:
        if e["event"] in ("started", "changed"):
            # A level change of an open alert closes the old row first.
            db.execute("UPDATE alerts SET ended = ? WHERE key = ? AND ended IS NULL", (int(time.time()), e["key"]))
            db.execute("INSERT INTO alerts (key, level, message, started) VALUES (?, ?, ?, ?)",
                       (e["key"], e["level"], e["message"], int(time.time())))
        else:
            db.execute("UPDATE alerts SET ended = ? WHERE key = ? AND ended IS NULL", (int(e["ended"]), e["key"]))
    db.commit()


def human(n):
    if n is None:
        return "?"
    for unit in ("B", "K", "M", "G", "T", "P"):
        if abs(n) < 1024 or unit == "P":
            return ("%.1f%s" % (n, unit)) if unit != "B" else "%d%s" % (n, unit)
        n /= 1024.0


def as_text(r):
    c, m, t = r["cpu"], r["memory"], r["temps"]
    lines = ["%s  up %dh%02dm" % (r["host"], r["uptime_seconds"] // 3600,
                                  r["uptime_seconds"] % 3600 // 60)]
    for a in r.get("alerts", []):
        lines.append("%s %s" % ("CRIT " if a["level"] == "crit" else "WARN ", a["message"]))
    lines.append("CPU  %5.1f%%  %s MHz  load %s  temp %s C" % (
        c["usage_percent"] or 0, c["freq_mhz"], c["load_avg"], t["cpu_celsius"]))
    lines.append("     cores: " + " ".join("%3.0f" % x for x in c["per_core_percent"]))
    lines.append("MEM  %5.1f%%  %s / %s   swap %s / %s" % (
        m["used_percent"] or 0, human(m["used_bytes"]), human(m["total_bytes"]),
        human(m["swap_used_bytes"]), human(m["swap_total_bytes"])))
    for g in r["gpus"]:
        lines.append("GPU%d %s  %s%%  %s C  vram %s / %s" % (
            g["index"], g["name"], g["usage_percent"], g["celsius"],
            human(g["mem_used_bytes"]), human(g["mem_total_bytes"])))
    for d in r["disks"]:
        lines.append("DISK %-20s %5.1f%%  %s / %s  (%s free)" % (
            d["mount"], d["used_percent"], human(d["used_bytes"]),
            human(d["total_bytes"]), human(d["free_bytes"])))
    for i in r.get("instances") or []:
        lines.append("%-4s %-22s %-8s cpu %5s%%  mem %s / %s  %s" % (
            {"vm": "VM", "container": "CT", "docker": "DKR"}.get(i["type"], "?"), i["name"][:22], i["status"],
            "-" if i.get("cpu_percent") is None else "%.1f" % i["cpu_percent"],
            human(i.get("mem_used_bytes")), human(i.get("mem_limit_bytes")), i.get("ipv4") or ""))
    for e in r.get("instance_errors") or []:
        lines.append("INST " + e)
    for s in t["sensors"]:
        lines.append("TEMP %-12s %-16s %5.1f C" % (s["chip"], s["label"], s["celsius"]))
    return "\n".join(lines)


def main():
    ap = argparse.ArgumentParser(description="Report machine health as JSON.")
    ap.add_argument("--stream", action="store_true", help="emit one JSON line per interval until stopped")
    ap.add_argument("-i", "--interval", type=float, default=None, help="seconds between samples (default 2, or 15 with --record)")
    ap.add_argument("--text", action="store_true", help="human-readable output instead of JSON")
    ap.add_argument("--record", action="store_true", help="sample forever into the history database")
    ap.add_argument("--history", metavar="SPAN", help="print history for the last SPAN (e.g. 1h, 24h, 7d, 30d) as JSON")
    ap.add_argument("--points", type=int, default=120, help="number of points in --history output (default 120)")
    ap.add_argument("--keys", help="comma-separated keys to include in --history (default all)")
    ap.add_argument("--db", default=DEFAULT_DB, help="history database (default %s)" % DEFAULT_DB)
    ap.add_argument("--alerts-file", default=DEFAULT_ALERTS_FILE, help="alert rules (default %s)" % DEFAULT_ALERTS_FILE)
    ap.add_argument("--alert-rules", action="store_true", help="print the alert rules in use, as JSON you can save to the alerts file")
    args = ap.parse_args()
    interval = max(0.5, args.interval or 2.0)

    if args.history:
        keys = [k.strip() for k in args.keys.split(",")] if args.keys else None
        print(json.dumps(history(args.db, parse_span(args.history), args.points, keys), separators=(",", ":")))
        return
    if args.record:
        import signal

        def on_term(*_):
            raise KeyboardInterrupt  # systemctl stop: finish cleanly
        signal.signal(signal.SIGTERM, on_term)
        try:
            record(max(1.0, args.interval or float(RECORD_INTERVAL)), args.db, args.alerts_file)
        except KeyboardInterrupt:
            pass
        return

    if args.alert_rules:
        rules, err = load_rules(args.alerts_file)
        if err:
            sys.stderr.write(err + "\n")
        print(json.dumps({"rules": rules}, indent=2))
        return

    watcher = InstanceWatcher(max(5.0, interval))
    if args.stream:
        watcher.start()
    elif watcher.enabled:
        watcher.poll()          # one-shot: two quick polls give CPU and network rates
        time.sleep(1.0)
        watcher.poll()
    s = Sampler(watcher)
    engine = AlertEngine(args.alerts_file)
    engine.seed(args.db)

    def sample():
        r = s.sample()
        r["alerts"], _ = engine.update(summarize(r), time.time())
        return r

    try:
        if not args.stream:
            time.sleep(0.5)
            r = sample()
            print(as_text(r) if args.text else json.dumps(r, indent=2))
            return
        time.sleep(min(interval, 1.0))
        while True:
            start = time.time()
            r = sample()
            if args.text:
                sys.stdout.write("\033[2J\033[H" + as_text(r) + "\n")
            else:
                sys.stdout.write(json.dumps(r, separators=(",", ":")) + "\n")
            sys.stdout.flush()
            time.sleep(max(0.0, interval - (time.time() - start)))
    except (KeyboardInterrupt, BrokenPipeError):
        pass


if __name__ == "__main__":
    main()
