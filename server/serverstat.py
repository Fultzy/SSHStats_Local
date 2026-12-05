#!/usr/bin/env python3
"""serverstat.py - report this Linux machine's health as JSON.

No dependencies beyond Python 3.6+ standard library. Reads /proc and /sys,
and calls nvidia-smi if it is installed.

  serverstat.py                 one JSON snapshot (CPU % sampled over 0.5 s)
  serverstat.py --stream -i 2   one JSON line every 2 s until stopped
  serverstat.py --text          one human-readable snapshot
"""
import argparse
import json
import os
import shutil
import socket
import subprocess
import sys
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


# ---------------------------------------------------------------- top level
def uptime_seconds():
    v = read("/proc/uptime")
    return int(float(v.split()[0])) if v else None


class Sampler:
    def __init__(self):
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
        self.t, self.cpu, self.io, self.net = now, cpu, io, net
        return report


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
    for s in t["sensors"]:
        lines.append("TEMP %-12s %-16s %5.1f C" % (s["chip"], s["label"], s["celsius"]))
    return "\n".join(lines)


def main():
    ap = argparse.ArgumentParser(description="Report machine health as JSON.")
    ap.add_argument("--stream", action="store_true", help="emit one JSON line per interval until stopped")
    ap.add_argument("-i", "--interval", type=float, default=2.0, help="seconds between samples (default 2)")
    ap.add_argument("--text", action="store_true", help="human-readable output instead of JSON")
    args = ap.parse_args()
    interval = max(0.5, args.interval)

    s = Sampler()
    try:
        if not args.stream:
            time.sleep(0.5)
            r = s.sample()
            print(as_text(r) if args.text else json.dumps(r, indent=2))
            return
        time.sleep(min(interval, 1.0))
        while True:
            start = time.time()
            r = s.sample()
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
