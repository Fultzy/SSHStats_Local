#!/usr/bin/env python3
# Update test: this comment only exists to give the updater something new to install.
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
import calendar
import csv
import errno
import io as _io
import ipaddress
import glob
import http.client
import json
import os
import re
import shutil
import socket
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time

VERSION = 1

# On Windows (Windows Server 2016+, Windows 10/11) the readings come from serverstat_win.py, which
# sits next to this file; everything after the readings (history, alerts, Discord) is shared.
IS_WINDOWS = sys.platform == "win32"
if IS_WINDOWS:
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    import serverstat_win
    serverstat_win.fix_stdout()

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
              "power.limit", "fan.speed", "clocks.sm", "uuid", "driver_version"]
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
            "clock_mhz": num(p[10]), "uuid": p[11], "driver": p[12],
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


_pci_names = {}


def pci_name(addr):
    """What lspci calls a PCI device: "NVIDIA GK110GL [Quadro K5200]" gives "Quadro K5200"."""
    if addr not in _pci_names:
        exe, name = shutil.which("lspci"), None
        if exe:
            try:
                out = subprocess.run([exe, "-s", addr], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                     universal_newlines=True, timeout=5).stdout.strip()
                m = re.search(r"\[([^\]]+)\](?: \(rev \w+\))?$", out)
                name = m.group(1) if m else (out.split(": ", 1)[1] if ": " in out else None)
            except (OSError, subprocess.SubprocessError):
                pass
        _pci_names[addr] = name
    return _pci_names[addr]


def nouveau_gpus(first_index=0):
    """NVIDIA cards on nouveau, the open driver Ubuntu starts with: name, temperature and fan
    from sysfs. It has no usage, VRAM or power numbers; those need NVIDIA's own driver."""
    gpus = []
    base = "/sys/class/drm"
    try:
        cards = sorted((c for c in os.listdir(base) if re.match(r"card\d+$", c)), key=lambda c: int(c[4:]))
    except OSError:
        return gpus
    for c in cards:
        dev = os.path.realpath(os.path.join(base, c, "device"))
        if os.path.basename(os.path.realpath(os.path.join(dev, "driver"))) != "nouveau":
            continue
        temp = fan = rpm = None
        for h in glob.glob(os.path.join(dev, "hwmon", "hwmon*")):
            t, pwm = read_int(os.path.join(h, "temp1_input")), read_int(os.path.join(h, "pwm1"))
            temp = round(t / 1000.0, 1) if t is not None else temp
            fan = min(100, pwm) if pwm is not None else fan   # nouveau's pwm1 is already a percentage
            rpm = read_int(os.path.join(h, "fan1_input"), rpm)
        gpus.append({
            "vendor": "nvidia", "index": first_index + len(gpus),
            "name": pci_name(os.path.basename(dev)) or "NVIDIA GPU", "driver": "nouveau",
            "usage_percent": None, "mem_busy_percent": None, "mem_used_bytes": None, "mem_total_bytes": None,
            "celsius": temp, "power_watts": None, "power_limit_watts": None,
            "fan_percent": fan, "fan_rpm": rpm, "clock_mhz": None,
        })
    return gpus


def gpu_section():
    nv = nvidia_gpus()
    return nv + nouveau_gpus(len(nv)) + amd_gpus()


# ---------------------------------------------------------------- AI: loaded models, programs on the GPUs
# (name, words in the command line, usual port, path that lists the models)
AI_SERVERS = (
    ("Ollama", ("ollama",), 11434, "/api/ps"),
    ("vLLM", ("vllm",), 8000, "/v1/models"),
    ("llama.cpp", ("llama-server",), 8080, "/v1/models"),
    ("SGLang", ("sglang",), 30000, "/v1/models"),
    ("LM Studio", ("lm-studio", "lmstudio", "llmster"), 1234, "/api/v0/models"),
)


def local_json(port, path, timeout=3):
    """GET a JSON answer from a program on this computer. Returns (data, error)."""
    c = http.client.HTTPConnection("127.0.0.1", port, timeout=timeout)
    try:
        c.request("GET", path)
        r = c.getresponse()
        if r.status in (401, 403):
            return None, "needs an API key to list its models"
        if r.status != 200:
            return None, "answered with HTTP %d" % r.status
        return json.loads(r.read(2000000).decode("utf-8", "replace")), None
    except (OSError, http.client.HTTPException, ValueError):
        return None, "not answering on port %d" % port
    finally:
        c.close()


def ai_models(data):
    """The models in memory, from Ollama's /api/ps, LM Studio's /api/v0/models or an OpenAI-style /v1/models."""
    out = []
    if not isinstance(data, dict):
        return out
    if isinstance(data.get("models"), list) and not isinstance(data.get("data"), list):   # Ollama
        for m in data["models"]:
            if not isinstance(m, dict):
                continue
            det = m.get("details") or {}
            out.append({"name": str(m.get("name") or m.get("model") or "?"),
                        "detail": " ".join(x for x in (det.get("parameter_size"), det.get("quantization_level")) if x),
                        "size_bytes": m.get("size"), "vram_bytes": m.get("size_vram"),
                        "context": m.get("context_length")})
        return out
    for m in data.get("data") or []:
        if not isinstance(m, dict):
            continue
        # LM Studio and llama.cpp's router also list models that are only on disk.
        state = m.get("state")
        if state is None and isinstance(m.get("status"), dict):
            state = m["status"].get("value")
        if state is not None and state != "loaded":
            continue
        meta = m.get("meta") if isinstance(m.get("meta"), dict) else {}
        out.append({"name": str(m.get("id") or "?").rsplit("/", 1)[-1], "detail": str(m.get("quantization") or ""),
                    "size_bytes": meta.get("size"), "vram_bytes": None,
                    "context": m.get("max_model_len") or m.get("loaded_context_length") or meta.get("n_ctx")})
    return out


def command_lines():
    """{pid: [program, argument, ...]} for every process (Linux)."""
    out = {}
    for d in os.listdir("/proc"):
        if d.isdigit():
            try:
                with open("/proc/%s/cmdline" % d, "rb") as f:
                    a = [x.decode("utf-8", "replace") for x in f.read().split(b"\0")]
            except OSError:
                continue
            if a[0]:
                out[int(d)] = [x for x in a if x]
    return out


def program_words(args):
    """The parts of a command line that say which program it is: the program itself and, for an
    interpreter, its script or module. Never other arguments, which can hold passwords."""
    words = [args[0]]
    if re.match(r"(python|node|uv|bash|sh)", os.path.basename(args[0])):
        rest = args[1:]
        for i, a in enumerate(rest):
            if a == "-m" and i + 1 < len(rest):
                words.append(rest[i + 1])
                break
            if a == "-c":
                break
            if not a.startswith("-"):
                words.append(a)
                break
    return words


def program_name(args):
    words = program_words(args)
    return os.path.basename(words[-1].rstrip("/")) or words[-1]


def find_ai_servers(cmds):
    """[(name, port, path)] of the model servers that are running."""
    ports = {}   # name -> ports given on a command line
    for args in cmds.values():
        words = program_words(args)
        words = " ".join([os.path.basename(words[0])] + words[1:]).lower()
        name = next((n for n, keys, _, _ in AI_SERVERS if any(k in words for k in keys)), None)
        if name is None:
            continue
        ports.setdefault(name, set())
        if name == "Ollama":
            continue   # the --port of its worker processes is internal
        for i, a in enumerate(args):
            v = a[7:] if a.startswith("--port=") else args[i + 1] if a == "--port" and i + 1 < len(args) else ""
            if v.isdigit() and 0 < int(v) < 65536:
                ports[name].add(int(v))
    return [(n, p, path) for n, _, usual, path in AI_SERVERS if n in ports for p in sorted(ports[n]) or [usual]]


def gpu_programs(cmds):
    """Programs computing on NVIDIA cards, with the VRAM each one holds (biggest first)."""
    exe = shutil.which("nvidia-smi")
    if not exe:
        return []

    def query(what):
        try:
            out = subprocess.run([exe, what, "--format=csv,noheader,nounits"], stdout=subprocess.PIPE,
                                 stderr=subprocess.DEVNULL, universal_newlines=True, timeout=5).stdout
        except (OSError, subprocess.SubprocessError):
            return []
        return [[x.strip() for x in ln.split(",")] for ln in out.strip().splitlines()]

    index = {r[1]: int(r[0]) for r in query("--query-gpu=index,uuid") if len(r) == 2 and r[0].isdigit()}
    procs = []
    for r in query("--query-compute-apps=gpu_uuid,pid,used_memory,process_name"):
        if len(r) < 4 or not r[1].isdigit():
            continue
        pid, user = int(r[1]), None
        if not IS_WINDOWS:
            try:
                import pwd
                user = pwd.getpwuid(os.stat("/proc/%d" % pid).st_uid).pw_name
            except (OSError, KeyError):
                pass
        name = program_name(cmds[pid]) if pid in cmds else re.split(r"[\\/]", ",".join(r[3:]))[-1]
        procs.append({"gpu": index.get(r[0]), "pid": pid, "name": name, "user": user,
                      "mem_bytes": int(r[2]) * 1048576 if r[2].isdigit() else None})
    return sorted(procs, key=lambda p: -(p["mem_bytes"] or 0))


def listening_ports():
    """TCP ports something listens on (Linux)."""
    ports = set()
    for f in ("/proc/net/tcp", "/proc/net/tcp6"):
        for ln in (read(f) or "").splitlines()[1:]:
            p = ln.split()
            if len(p) > 3 and p[3] == "0A":
                ports.add(int(p[1].rsplit(":", 1)[1], 16))
    return ports


def remote_desktop(cmds):
    """Can Remote Desktop (RDP) reach this computer's own screen, and through which program?"""
    if IS_WINDOWS:
        import winreg
        try:
            with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"SYSTEM\CurrentControlSet\Control\Terminal Server") as k:
                on = winreg.QueryValueEx(k, "fDenyTSConnections")[0] == 0
        except OSError:
            on = False
        return {"on": on, "server": "windows", "port": 3389}
    names = {os.path.basename(a[0]) for a in cmds.values()}
    kind = "xrdp" if "xrdp" in names else "gnome" if "gnome-remote-desktop-daemon" in names else None
    ports = listening_ports()
    # GNOME uses the next port when 3389 is taken (Desktop Sharing beside Remote Login).
    port = next((p for p in (3389, 3390) if p in ports), None) if kind else None
    return {"on": port is not None, "server": kind, "port": port or 3389}


class AiWatcher:
    """Loaded models, programs on the GPUs and whether remote desktop is on, read in the
    background every 10 seconds so a slow model server never holds up a reading."""

    def __init__(self):
        self.data = {}
        self.lock = threading.Lock()

    def start(self):
        t = threading.Thread(target=self.loop, name="ai")
        t.daemon = True
        t.start()
        return self

    def loop(self):
        while True:
            try:
                self.poll()
            except Exception as e:  # never stop the readings
                with self.lock:
                    self.data = {"ai": {"servers": [], "programs": [], "error": str(e)}}
            time.sleep(10)

    def poll(self):
        cmds = {} if IS_WINDOWS else command_lines()
        servers = []
        for name, port, path in (find_ai_servers(cmds) if not IS_WINDOWS else [(n, p, u) for n, _, p, u in AI_SERVERS[:1]]):
            data, err = local_json(port, path)
            if err and IS_WINDOWS:
                continue   # there we only try Ollama's port, so no answer means not running
            servers.append({"name": name, "port": port, "models": ai_models(data), "error": err})
        programs = gpu_programs(cmds)
        out = {"remote_desktop": remote_desktop(cmds)}
        if servers or programs:
            out["ai"] = {"servers": servers, "programs": programs}
        with self.lock:
            self.data = out

    def add_to(self, report):
        with self.lock:
            report.update(self.data)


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


def iface_kind(name):
    """What sort of network interface this is, from /sys/class/net."""
    base = "/sys/class/net/" + name
    if os.path.isdir(base + "/bridge"):
        return "bridge"
    if os.path.isdir(base + "/bonding"):
        return "bond"
    if os.path.exists(base + "/tun_flags"):
        return "tap"
    if os.path.exists("/proc/net/vlan/" + name):
        return "vlan"
    if name.startswith(("veth", "vnet")):
        return "veth"
    if os.path.exists(base + "/device"):
        return "physical"
    return "virtual"


def mark_counted(entries):
    """Decide which interfaces make up the server's total traffic.

    Traffic of a VM or container crosses its tap/veth, then the bridge, then the
    physical card, so adding them all up counts the same bytes two or three times
    (and a VM's upload even shows up as the host's download on the bridge). The
    total is the physical cards only; bridges and taps stay listed on their own.
    If there are no physical cards (the server is itself a VM), bonds, VLANs and
    other virtual cards count instead."""
    for e in entries:
        e["kind"] = iface_kind(e["name"])
    phys = [e for e in entries if e["kind"] == "physical"]
    pick = phys or [e for e in entries if e["kind"] in ("bond", "virtual")] or \
        [e for e in entries if e["kind"] == "vlan"] or entries
    ids = set(id(e) for e in pick)
    for e in entries:
        e["counted"] = id(e) in ids
    return entries


def net_total(entries, key):
    """Sum of a rate over the counted interfaces (all of them for old samples)."""
    return sum(x.get(key) or 0 for x in entries if x.get("counted", True))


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


def run_json(args, timeout=20, any_exit=False):
    """Run a command; returns (stdout, error message). With any_exit the
    output is returned even when the exit code isn't 0 (smartctl uses it
    as a bit mask of findings)."""
    try:
        p = subprocess.run(args, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                           universal_newlines=True, timeout=timeout)
    except (OSError, subprocess.SubprocessError) as e:
        return None, "%s: %s" % (args[0], e)
    if p.returncode != 0:
        err = (p.stderr or "").strip().splitlines()
        return (p.stdout if any_exit else None), "%s: %s" % (args[0], err[-1] if err else "exit code %d" % p.returncode)
    return p.stdout, None


EXTRA_PATH = "/snap/bin:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"


def find_exe(name):
    """shutil.which, also looking in /snap/bin (LXD) and the sbin folders, which a
    non-login ssh session often leaves off PATH."""
    return shutil.which(name) or shutil.which(name, path=EXTRA_PATH)


def lxd_cli():
    """LXD's client is called lxc. Only count it when it really is LXD's (the snap,
    or one that answers to 'lxc version' with a server line)."""
    exe = find_exe("lxc")
    if not exe:
        return None
    if exe.startswith("/snap/") or os.path.exists("/snap/bin/lxd") or os.path.exists("/usr/sbin/lxd") or os.path.exists("/usr/bin/lxd"):
        return exe
    return None


def incus_instances():
    return incus_like_instances(find_exe("incus"), "incus", "incus-admin")


def lxd_instances():
    return incus_like_instances(lxd_cli(), "lxd", "lxd")


_lease_cache = {}   # (exe, project, network) -> (time, {mac: ipv4})


def lease_ipv4(exe, inst, cfg):
    """IPv4 of a VM from its managed network's DHCP leases, matched by MAC. For VMs whose
    agent isn't running (Windows without the incus agent), where Incus reports no addresses."""
    project = inst.get("project") or "default"
    for dev_name, dev in ((inst.get("expanded_devices") or {}).items()):
        if not isinstance(dev, dict) or dev.get("type") != "nic":
            continue
        mac = (cfg.get("volatile.%s.hwaddr" % dev_name) or dev.get("hwaddr") or "").lower()
        net = dev.get("network")
        if not mac or not net:
            continue
        key = (exe, project, net)
        hit = _lease_cache.get(key)
        if not hit or time.time() - hit[0] > 30:
            args = [exe, "network", "list-leases", net, "--format", "json"]
            if project != "default":
                args[1:1] = ["--project", project]
            out, err = run_json(args, timeout=10)
            leases = {}
            try:
                for l in json.loads(out or "[]") if not err else []:
                    a = l.get("address") or ""
                    if l.get("hwaddr") and re.match(r"^\d{1,3}(\.\d{1,3}){3}$", a):
                        leases[l["hwaddr"].lower()] = a
            except (ValueError, AttributeError):
                pass
            hit = _lease_cache[key] = (time.time(), leases)
        if mac in hit[1]:
            return hit[1][mac]
    return None


def qemu_host_usage(pid):
    """(CPU time in ns, resident memory in bytes) of a VM's QEMU process as the server sees it.
    /proc/PID/stat and status are readable by any user."""
    try:
        pid = int(pid or 0)
    except (TypeError, ValueError):
        return None, None
    if pid <= 0:
        return None, None
    cpu = rss = None
    try:
        with open("/proc/%d/stat" % pid) as f:
            fields = f.read().rsplit(")", 1)[1].split()
        cpu = (int(fields[11]) + int(fields[12])) * 1e9 / os.sysconf("SC_CLK_TCK")
    except (OSError, ValueError, IndexError):
        pass
    try:
        with open("/proc/%d/status" % pid) as f:
            for line in f:
                if line.startswith("VmRSS:"):
                    rss = int(line.split()[1]) * 1024
                    break
    except (OSError, ValueError, IndexError):
        pass
    return cpu, rss


# ---------------------------------------------------------------- guest agent and Windows reporter
# The Incus agent inside a VM lets the server run commands in it ("incus exec"), which is what the
# Shell button and in-guest stats need. Linux images from images: ship it; VMs installed from an
# ISO don't. Windows gets real numbers from a small ServerPerf reporter instead: a PowerShell
# service inside Windows that answers http://VM-IP:47391/ with its own CPU, memory, processes and
# disk use. It needs no agent (Incus 6.0 has no Windows agent) and only answers the local subnet.
WIN_REPORTER_PORT = 47391
_guest_cache = {}   # ipv4 -> (time, result)


def has_agent_drive(inst):
    return any(isinstance(d, dict) and d.get("type") == "disk" and d.get("source") == "agent:config"
               for d in (inst.get("expanded_devices") or {}).values())


def guest_report(ipv4):
    """The Windows reporter's numbers for a VM, cached; None when it doesn't answer."""
    if not ipv4:
        return None
    hit = _guest_cache.get(ipv4)
    # Ask every poll while it answers; otherwise once a minute, so a VM without it costs nothing.
    if hit and time.time() - hit[0] < (4 if hit[1] else 60):
        return hit[1]
    res = None
    try:
        import urllib.request
        with urllib.request.urlopen("http://%s:%d/" % (ipv4, WIN_REPORTER_PORT), timeout=2) as r:
            res = json.loads(r.read(65536).decode("utf-8", "replace").lstrip("\ufeff"))
        if not isinstance(res, dict) or res.get("app") != "serverperf-reporter":
            res = None
    except Exception:
        res = None
    _guest_cache[ipv4] = (time.time(), res)
    return res


_pool_cache = {}   # exe -> (time, {pool name: driver})


def storage_driver(exe, inst):
    """Storage driver (zfs, btrfs, lvm, dir, ...) of the pool holding an instance's root disk.
    Matters for restores: ZFS can only go back to the newest snapshot."""
    pool = ((inst.get("expanded_devices") or {}).get("root") or {}).get("pool")
    if not pool:
        return None
    hit = _pool_cache.get(exe)
    if not hit or time.time() - hit[0] > 300:
        out, err = run_json([exe, "storage", "list", "--format", "json"], timeout=10)
        pools = {}
        try:
            for p in json.loads(out or "[]") if not err else []:
                if isinstance(p, dict) and p.get("name"):
                    pools[p["name"]] = p.get("driver")
        except ValueError:
            pass
        hit = _pool_cache[exe] = (time.time(), pools)
    return hit[1].get(pool)


_pool_space_cache = {}   # exe -> (time, [pool dicts])


def storage_pools(exe, source):
    """Incus/LXD storage pools with their size and use, for the nested Storage card.
    Polled at most every 30 seconds: the numbers move slowly."""
    if not exe:
        return []
    hit = _pool_space_cache.get(exe)
    if hit and time.time() - hit[0] < 30:
        return [dict(p) for p in hit[1]]
    out, err = run_json([exe, "storage", "list", "--format", "json"], timeout=10)
    pools = []
    try:
        listed = json.loads(out or "[]") if not err else []
    except ValueError:
        listed = []
    for p in listed if isinstance(listed, list) else []:
        if not isinstance(p, dict) or not p.get("name") or not POOL_RE.match(p["name"]):
            continue
        cfg = p.get("config") or {}
        res, rerr = run_json([exe, "query", "/1.0/storage-pools/%s/resources" % p["name"]], timeout=10)
        space = {}
        try:
            space = (json.loads(res or "{}") or {}).get("space") or {} if not rerr else {}
        except ValueError:
            pass
        total, used = space.get("total") or None, space.get("used")
        pools.append({
            "name": p["name"], "source": source, "driver": p.get("driver") or "",
            "backing": cfg.get("source") or cfg.get("lvm.vg_name") or cfg.get("zfs.pool_name") or "",
            "total_bytes": total, "used_bytes": used,
            "free_bytes": total - used if total and used is not None else None,
            "used_percent": round(100.0 * used / total, 1) if total and used is not None else None,
        })
    _pool_space_cache[exe] = (time.time(), pools)
    return [dict(p) for p in pools]


POOL_MOUNT_RE = re.compile(r"/storage-pools/([^/]+)(?:/(containers|virtual-machines)/([^/]+))?$")


def storage_tree(pools, instances, disks):
    """Nest instances under the storage pool they live on, and a pool under the
    filesystem that holds it (dir pools and loop-file pools). Marks the disks rows
    that belong to a pool with "pool", so viewers can leave them out of the
    top level: they show up as the pool's children instead."""
    by_mount = {}
    for d in disks:
        m = POOL_MOUNT_RE.search(d["mount"])
        if m:
            d["pool"] = m.group(1)
            if m.group(3):
                d["instance"] = m.group(3)
                by_mount[(m.group(1), m.group(3))] = d
    plain = [d["mount"] for d in disks if "pool" not in d]
    for p in pools:
        p["parent_mount"] = None
        src = p.get("backing") or ""
        if src.startswith("/"):
            # A dir pool, or a btrfs/zfs pool kept in an image file: it shares that filesystem's space.
            best = None
            for mnt in plain:
                if src == mnt or src.startswith(mnt.rstrip("/") + "/"):
                    if best is None or len(mnt) > len(best):
                        best = mnt
            p["parent_mount"] = best
        kids = []
        for i in instances:
            if i.get("pool") != p["name"] or i.get("source") != p["source"]:
                continue
            used, total = i.get("disk_used_bytes"), i.get("disk_total_bytes")
            pctu = round(100.0 * used / total, 1) if used is not None and total else None
            d = by_mount.get((p["name"], i.get("_volume") or i["name"]))
            if d:   # a mounted container: the same numbers df (and the old flat rows) give
                used, total, pctu = d.get("used_bytes"), d.get("total_bytes"), d.get("used_percent")
            kids.append({
                "name": i["name"], "type": i["type"], "status": i["status"],
                "used_bytes": used, "total_bytes": total, "used_percent": pctu,
                "mount": d["mount"] if d else None,
                "snapshots": len(i.get("snapshots") or []),
                "snapshot_newest": max([_iso_epoch(x.get("created")) or 0 for x in i.get("snapshots") or []] or [0]) or None,
            })
        kids.sort(key=lambda k: (k["type"] != "container", k["name"]))
        p["instances"] = kids
    return pools


def _snap_pattern_re(cfg):
    """Regex for the names Incus/LXD gives automatic snapshots (snapshots.pattern, default snap%d)."""
    pat = cfg.get("snapshots.pattern") or "snap%d"
    parts = re.split(r"(%d|\{\{.*?\}\})", pat)
    rx = "".join(r"\d+" if x == "%d" else ".+" if x.startswith("{{") else re.escape(x) for x in parts if x)
    try:
        return re.compile("^" + rx + "$")
    except re.error:
        return re.compile(r"^snap\d+$")


def snapshot_list(inst, cfg):
    """Snapshots of one Incus/LXD instance: name, created, when Incus deletes it (expires, epoch or
    None) and whether the schedule took it (auto)."""
    auto = _snap_pattern_re(cfg)
    res = []
    for sn in inst.get("snapshots") or []:
        if not isinstance(sn, dict) or not sn.get("name"):
            continue
        exp = sn.get("expires_at") or ""
        exp_t = None if exp.startswith("0001-") else _iso_epoch(exp)
        res.append({"name": sn.get("name"), "created": sn.get("created_at"), "expires": exp_t,
                    "auto": bool(auto.match(sn["name"])), "stateful": bool(sn.get("stateful"))})
    return res


_cron_next_cache = {}   # (expr, minute) -> next epoch


def snap_schedule_info(cfg, status):
    """The instance's automatic snapshot settings in plain words, or None when it has none."""
    sch = (cfg.get("snapshots.schedule") or "").strip()
    if not sch:
        return None
    is_cron = len(sch.split()) == 5 or sch in CRON_AT
    when_stopped = str(cfg.get("snapshots.schedule.stopped", "false")).lower() == "true"
    nxt = None
    if is_cron and (status == "running" or when_stopped):
        key = (sch, int(time.time() // 60))
        if key not in _cron_next_cache:
            if len(_cron_next_cache) > 200:
                _cron_next_cache.clear()
            _cron_next_cache[key] = cron_next(sch)
        nxt = _cron_next_cache[key]
    return {"schedule_raw": sch, "text": cron_text(sch) if is_cron else sch, "expiry": cfg.get("snapshots.expiry") or "",
            "snapshots_when_stopped": when_stopped, "paused": status != "running" and not when_stopped, "next": nxt}


def instance_os(cfg):
    """"windows" when the instance is marked or reported as Windows, else None."""
    for k in ("user.serverperf.os", "image.os", "image.description"):
        if "windows" in (cfg.get(k) or "").lower():
            return "windows"
    return None


def incus_like_instances(exe, source, group):
    """Incus and LXD share one command line and JSON format."""
    if not exe:
        return [], None
    out, err = run_json([exe, "list", "--all-projects", "--format", "json"])
    if err and "all-projects" in err:
        out, err = run_json([exe, "list", "--format", "json"])
    if err:
        if "permission denied" in err.lower() or "socket" in err.lower():
            err += " (add this user to the %s group: sudo usermod -aG %s $USER, then reconnect)" % (group, group)
        elif source == "lxd" and ("not initialized" in err.lower() or "no such file" in err.lower()):
            return [], None
        return [], err
    try:
        data = json.loads(out or "[]")
    except ValueError as e:
        return [], "%s: bad JSON (%s)" % (source, e)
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
        status0 = (inst.get("status") or st.get("status") or "").lower()
        if ipv4 is None and status0 == "running" and inst.get("type") == "virtual-machine":
            # No agent inside (a fresh Windows VM, say): look the address up in the bridge's DHCP leases.
            ipv4 = lease_ipv4(exe, inst, cfg)
        disk = 0
        for d in (st.get("disk") or {}).values():
            if isinstance(d, dict):
                disk += d.get("usage") or 0
        root_dev = (inst.get("expanded_devices") or {}).get("root") or {}
        disk_total = ((st.get("disk") or {}).get("root") or {}).get("total") or parse_size(root_dev.get("size")) or None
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
        mem_used = mem.get("usage") if status == "running" else None
        procs = st.get("processes") if status == "running" else None
        cpu_ns = (st.get("cpu") or {}).get("usage")
        # A VM whose agent isn't running (Windows, say) reports processes -1 and no CPU or memory use.
        # Fall back to what the server sees of its QEMU process: CPU time and resident memory.
        agentless = status == "running" and inst.get("type") == "virtual-machine" and (procs is None or procs < 0)
        agent = None
        reporter = None
        if agentless:
            procs = None
            agent = False
            hc, hm = qemu_host_usage(st.get("pid"))
            if hc is not None:
                cpu_ns = hc
            if hm:
                mem_used = hm
        if status == "running" and inst.get("type") == "virtual-machine" and instance_os(cfg) == "windows":
            rep = guest_report(ipv4)
            reporter = bool(rep)
            if rep:
                # Real numbers from inside Windows. CPU stays the QEMU process's share of the
                # server, so it matches every other instance and the history charts.
                used, total = rep.get("mem_used_bytes"), rep.get("mem_total_bytes")
                if isinstance(used, (int, float)) and used > 0:
                    mem_used = int(used)
                if isinstance(total, (int, float)) and total > 0 and not limit:
                    limit = total
                if isinstance(rep.get("processes"), int):
                    procs = rep["processes"]
                if isinstance(rep.get("disk_used_bytes"), (int, float)) and not disk:
                    disk = int(rep["disk_used_bytes"])
        res.append({
            "source": source,
            "name": name if not project or project == "default" else "%s/%s" % (project, name),
            "type": "vm" if inst.get("type") == "virtual-machine" else "container",
            "status": status,
            "image": (cfg.get("image.os") or "") + (" " + cfg.get("image.release") if cfg.get("image.release") else ""),
            "cpu_limit": cores or ncpu,
            "mem_used_bytes": mem_used,
            "mem_limit_bytes": int(limit) if limit else None,
            "disk_used_bytes": disk or None,
            "processes": procs,
            "agent": agent,
            "reporter": reporter,
            "agent_drive": has_agent_drive(inst) if inst.get("type") == "virtual-machine" else None,
            "ipv4": ipv4,
            "rdp_user": cfg.get("user.serverperf.rdp_user") or None,
            "os": instance_os(cfg),
            "limits": {"cpu": cfg.get("limits.cpu") or "", "memory": cfg.get("limits.memory") or "",
                       "disk": ((inst.get("expanded_devices") or {}).get("root") or {}).get("size") or ""},
            "snapshots": snapshot_list(inst, cfg),
            "snap_schedule": snap_schedule_info(cfg, status),
            "autostart": "always" if _bool(cfg.get("boot.autostart")) else ("never" if cfg.get("boot.autostart") not in (None, "", "last-state") else "last"),
            "storage_driver": storage_driver(exe, inst),
            "pool": root_dev.get("pool") or None,
            "disk_total_bytes": int(disk_total) if disk_total else None,
            "_volume": "%s_%s" % (project, name) if project and project != "default" else name,
            "_cpu_ns": cpu_ns,
            "_rx": rx, "_tx": tx,
        })
    return res, None


def docker_instances():
    return docker_like_instances(find_exe("docker"), "docker")


def podman_instances():
    exe = find_exe("podman")
    # podman-docker makes "docker" run podman: don't list the same containers twice.
    d = find_exe("docker")
    if exe and d and os.path.realpath(d) == os.path.realpath(exe):
        return [], None
    return docker_like_instances(exe, "podman")


def docker_like_instances(exe, source):
    """Docker and Podman take the same ps/stats commands. Podman's JSON
    sometimes spells keys differently, so both spellings are read."""
    if not exe:
        return [], None
    out, err = run_json([exe, "ps", "-a", "--format", "{{json .}}"])
    if err:
        if "permission denied" in err.lower() and source == "docker":
            return [], err + " (add this user to the docker group: sudo usermod -aG docker $USER, then reconnect)"
        return [], None   # installed but its daemon isn't running: nothing to show
    items = {}
    for line in (out or "").splitlines():
        try:
            c = json.loads(line)
        except ValueError:
            continue
        name = c.get("Names") or c.get("ID") or c.get("Id") or "?"
        if isinstance(name, list):
            name = name[0] if name else "?"
        state = c.get("State") or "unknown"
        if isinstance(state, dict):
            state = state.get("Status") or "unknown"
        items[name] = {
            "source": source, "name": name, "type": source,
            "status": str(state).lower(), "image": c.get("Image") or "",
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
            g = lambda *keys: next((c[k] for k in keys if c.get(k) not in (None, "")), None)
            i = items.get(g("Name", "name"))
            if not i:
                continue
            try:
                # 100% = one core; we report percent of the whole host.
                i["cpu_percent"] = round(float(str(g("CPUPerc", "cpu_percent", "CPU") or "0").rstrip("%")) / (os.cpu_count() or 1), 1)
            except ValueError:
                pass
            used, _, lim = str(g("MemUsage", "mem_usage") or "").partition("/")
            i["mem_used_bytes"] = parse_size(used)
            i["mem_limit_bytes"] = parse_size(lim)
            rx, _, tx = str(g("NetIO", "net_io") or "").partition("/")
            i["_rx"], i["_tx"] = parse_size(rx), parse_size(tx)
            try:
                i["processes"] = int(g("PIDs", "pids"))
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
        self.enabled = bool(find_exe("incus") or find_exe("docker") or find_exe("podman") or lxd_cli())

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
        for fn in (incus_instances, lxd_instances, docker_instances, podman_instances):
            got, err = fn()
            items += got
            if err:
                errors.append(err)
        pools = []
        for exe, src in ((find_exe("incus"), "incus"), (lxd_cli(), "lxd")):
            if exe and any(i["source"] == src for i in items):
                try:
                    pools += storage_pools(exe, src)
                except Exception as e:
                    errors.append("storage pools: %s" % e)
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
            self.items, self.errors, self.pools = items, errors, pools

    def snapshot(self):
        with self.lock:
            return [dict(i) for i in self.items], list(self.errors)

    def pool_snapshot(self):
        with self.lock:
            return [dict(p) for p in getattr(self, "pools", [])], [dict(i) for i in self.items]


# ---------------------------------------------------------------- disk health
# RAID and drive health needs root, so a root timer (set up by install.sh)
# runs "--health-write" every few minutes into HEALTH_FILE, and every normal
# reading just includes that file. Sources, best first:
#   perccli64 / storcli64  Dell PERC (LSI MegaRAID): controller, battery,
#                          virtual disks, physical drives and their error counts
#   smartctl               SMART for drives, including ones behind a PERC
#                          (-d megaraid,N), and plain SATA / NVMe drives
HEALTH_FILE = "/var/lib/serverperf/disk-health.json"
KNOWN_DRIVES_FILE = "/var/lib/serverperf/known-drives.json"
RAID_TOOLS = ["perccli64", "perccli", "storcli64", "storcli",
              "/opt/MegaRAID/perccli/perccli64", "/opt/MegaRAID/perccli/perccli",
              "/opt/MegaRAID/storcli/storcli64", "/opt/MegaRAID/storcli/storcli"]

# perccli abbreviations -> (words, severity 0 ok / 1 warn / 2 crit)
VD_STATES = {"optl": ("Optimal", 0), "pdgd": ("Partially degraded", 1), "dgrd": ("Degraded", 2),
             "ofln": ("Offline", 2), "rec": ("Recovering", 1), "cac": ("CacheCade", 0),
             "rbld": ("Rebuilding", 1)}
PD_STATES = {"onln": ("Online", 0), "offln": ("Offline", 2), "ugood": ("Unconfigured (good)", 0),
             "ubad": ("Unconfigured (bad)", 2), "ghs": ("Hot spare", 0), "dhs": ("Hot spare", 0),
             "rbld": ("Rebuilding", 1), "cpybck": ("Copyback", 1), "failed": ("Failed", 2),
             "jbod": ("JBOD", 0), "msng": ("Missing", 2), "sntze": ("Sanitizing", 1),
             "ushld": ("Shielded", 1), "dshld": ("Shielded", 1), "hshld": ("Shielded", 1)}


def find_raid_tool():
    for t in RAID_TOOLS:
        p = t if t.startswith("/") else shutil.which(t)
        if p and os.access(p, os.X_OK):
            return p
    return None


def first_int(s):
    m = re.search(r"-?\d+", "" if s is None else str(s))
    return int(m.group()) if m else None


def pick(d, *suffixes):
    """d's value whose key ends with one of suffixes (perccli keys embed the drive path)."""
    for k, v in (d or {}).items():
        if any(k.endswith(s) for s in suffixes):
            return v
    return None


def ctl_prefix(cid):
    return "" if cid in (0, "0", None) else "c%s " % cid


def perc_health(tool):
    out = {"controllers": [], "volumes": [], "drives": []}
    txt, err = run_json([tool, "/call", "show", "all", "J"], timeout=60, any_exit=True)
    if not txt:
        return None, err
    try:
        data = json.loads(txt)
    except ValueError:
        return None, "%s gave no JSON" % os.path.basename(tool)
    for c in data.get("Controllers", []):
        rd = c.get("Response Data") or {}
        cid = (c.get("Command Status") or {}).get("Controller", len(out["controllers"]))
        basics, status, hw = rd.get("Basics") or {}, rd.get("Status") or {}, rd.get("HwCfg") or {}
        cs = status.get("Controller Status") or "?"
        ctl = {"id": cid, "model": basics.get("Model") or "RAID controller", "status": cs,
               "ok": 0 if cs.lower() == "optimal" else 1,
               "temp_c": first_int(pick(hw, "ROC temperature(Degree Celsius)", "ROC temperature(Degree Celcius)")),
               "battery": None}
        for key in ("BBU_Info", "Cachevault_Info"):
            for b in rd.get(key) or []:
                st = b.get("State") or "?"
                low = st.lower()
                sev = 0 if low in ("optimal", "learning", "charging") or "learn" in low else 2 if "fail" in low or "missing" in low else 1
                ctl["battery"] = {"type": "BBU" if key == "BBU_Info" else "CacheVault", "model": b.get("Model"),
                                  "state": st, "ok": sev, "temp_c": first_int(b.get("Temp"))}
        out["controllers"].append(ctl)
        for v in rd.get("VD LIST") or []:
            words, sev = VD_STATES.get(str(v.get("State", "")).lower(), (v.get("State") or "?", 1))
            out["volumes"].append({"id": ctl_prefix(cid) + str(v.get("DG/VD")), "name": (v.get("Name") or "").strip(),
                                   "raid": v.get("TYPE"), "state": words, "ok": sev, "size": v.get("Size"),
                                   "controller": cid})
        for p in rd.get("PD LIST") or []:
            words, sev = PD_STATES.get(str(p.get("State", "")).lower(), (p.get("State") or "?", 1))
            slot = str(p.get("EID:Slt") or "").strip()
            out["drives"].append({"slot": ctl_prefix(cid) + slot, "did": p.get("DID"), "controller": cid,
                                  "model": (p.get("Model") or "").strip(), "size": p.get("Size"),
                                  "media": p.get("Med"), "interface": p.get("Intf"), "group": p.get("DG"),
                                  "state": words, "ok": sev})
    # Per-drive error counters and temperature.
    for path in ("/call/eall/sall", "/call/sall"):
        txt, err = run_json([tool, path, "show", "all", "J"], timeout=90, any_exit=True)
        if err or not txt:
            continue
        try:
            data = json.loads(txt)
        except ValueError:
            continue
        found = False
        for c in data.get("Controllers", []):
            rd = c.get("Response Data") or {}
            cid = (c.get("Command Status") or {}).get("Controller")
            for k, det in rd.items():
                if not k.endswith("Detailed Information") or not isinstance(det, dict):
                    continue
                m = re.search(r"/c(\d+)(?:/e(\d+))?/s(\d+)", k)
                if not m:
                    continue
                slot = ctl_prefix(int(m.group(1))) + "%s:%s" % (m.group(2) or "", m.group(3))
                st = pick(det, " State") or {}
                attrs = pick(det, " Device attributes") or {}
                for drv in out["drives"]:
                    if drv["slot"] == slot:
                        found = True
                        drv["media_errors"] = first_int(st.get("Media Error Count"))
                        drv["other_errors"] = first_int(st.get("Other Error Count"))
                        drv["predictive_failures"] = first_int(st.get("Predictive Failure Count"))
                        drv["smart_alert"] = str(st.get("S.M.A.R.T alert flagged by drive", "No")).strip().lower() == "yes"
                        drv["temp_c"] = first_int(st.get("Drive Temperature"))
                        drv["serial"] = (attrs.get("SN") or "").strip() or None
                        drv["firmware"] = (attrs.get("Firmware Revision") or "").strip() or None
        if found:
            break
    return out, None


def smart_one(args):
    """smartctl -j for one device; None if it says nothing useful."""
    txt, _ = run_json(["smartctl", "-j", "-a"] + args, timeout=60, any_exit=True)
    try:
        j = json.loads(txt or "")
    except ValueError:
        return None
    if not j.get("model_name") and not j.get("scsi_model_name") and not j.get("model_family"):
        return None
    d = {"model": j.get("model_name") or j.get("scsi_model_name") or j.get("model_family"),
         "serial": j.get("serial_number"),
         "size_bytes": (j.get("user_capacity") or {}).get("bytes"),
         "media": "SSD" if j.get("rotation_rate") == 0 or "nvme" in str(j.get("device", {}).get("type")) else "HDD",
         "smart_passed": (j.get("smart_status") or {}).get("passed"),
         "temp_c": (j.get("temperature") or {}).get("current"),
         "power_on_hours": (j.get("power_on_time") or {}).get("hours")}
    for a in (j.get("ata_smart_attributes") or {}).get("table") or []:
        raw = (a.get("raw") or {}).get("value")
        if a.get("id") == 5:
            d["reallocated"] = raw
        elif a.get("id") == 197:
            d["pending"] = raw
        elif a.get("id") == 198:
            d["uncorrectable"] = raw
    nv = j.get("nvme_smart_health_information_log")
    if nv:
        d["media_errors"] = nv.get("media_errors")
        d["wear_percent"] = nv.get("percentage_used")
    if j.get("scsi_grown_defect_list") is not None:
        d["reallocated"] = j.get("scsi_grown_defect_list")
    return d


def norm_serial(x):
    return re.sub(r"\s+", "", str(x or "")).upper()


def smart_health(perc_drives):
    """SMART for every drive smartctl can see. Drives behind the PERC
    (type megaraid,N or sat+megaraid,N) are matched to perccli's by device
    id, and any drive by serial number, so each disk is listed once."""
    txt, err = run_json(["smartctl", "--scan-open", "-j"], timeout=60, any_exit=True)
    if err and not txt:
        return [], err
    try:
        devs = json.loads(txt or "{}").get("devices") or []
    except ValueError:
        return [], "smartctl --scan-open gave no JSON"
    by_did = {d.get("did"): d for d in perc_drives if d.get("did") is not None}
    by_serial = {norm_serial(d.get("serial")): d for d in perc_drives if d.get("serial")}
    extra = []
    for dev in devs:
        name, typ = dev.get("name"), dev.get("type") or ""
        s = smart_one(["-d", typ, name] if typ else [name])
        if not s:
            continue
        if "PERC" in str(s.get("model")).upper() or "VIRTUAL" in str(s.get("model")).upper():
            continue   # a RAID volume, not a drive
        m = re.search(r"megaraid,(\d+)", typ)
        did = int(m.group(1)) if m else None
        d = by_did.get(did) if did is not None else None
        if d is None and s.get("serial"):
            d = by_serial.get(norm_serial(s["serial"]))
        if d is not None:
            for k, v in s.items():
                if v is not None and d.get(k) is None:
                    d[k] = v
            continue
        s.update(slot=("megaraid %d" % did) if did is not None else name.replace("/dev/", ""),
                 did=did, state="Online", ok=0)
        if s.get("serial"):
            by_serial[norm_serial(s["serial"])] = s
        extra.append(s)
    return extra, None


def collect_health():
    h = {"time": int(time.time()), "tool": None, "controllers": [], "volumes": [], "drives": [], "errors": []}
    if os.geteuid() != 0:
        h["errors"].append("disk health needs root (the install script sets up a root timer for it)")
    tool = find_raid_tool()
    if tool:
        got, err = perc_health(tool)
        if err:
            h["errors"].append(err)
        if got:
            h.update(got)
            h["tool"] = os.path.basename(tool)
    if shutil.which("smartctl"):
        extra, err = smart_health(h["drives"])
        if err:
            h["errors"].append(err)
        h["drives"] += extra
        h["tool"] = (h["tool"] + " + smartctl") if h["tool"] else "smartctl"
    elif not tool:
        h["errors"].append("install smartmontools (and Dell perccli for RAID status) to see disk health")
    # Grade each drive by its counters as well as its state.
    for d in h["drives"]:
        why = []
        if d.get("smart_passed") is False:
            why.append("SMART says failing")
            d["ok"] = 2
        if d.get("smart_alert"):
            why.append("SMART alert")
        if (d.get("predictive_failures") or 0) > 0:
            why.append("predicted to fail")
        if (d.get("pending") or 0) > 0:
            why.append("%d sectors pending" % d["pending"])
        if (d.get("reallocated") or 0) >= 50:
            why.append("%d sectors reallocated" % d["reallocated"])
        if why and d.get("ok", 0) < 1:
            d["ok"] = 1
        d["problems"] = why
    remember_drives(h)
    return h


def remember_drives(h):
    """Keep the drives seen before; one that disappears shows as missing
    (a failed drive behind a RAID controller can simply vanish)."""
    try:
        with open(KNOWN_DRIVES_FILE) as f:
            known = json.load(f)
    except (OSError, ValueError):
        known = {}
    seen = {d["slot"] for d in h["drives"]}
    serials = {norm_serial(d.get("serial")) for d in h["drives"] if d.get("serial")}
    for slot, info in list(known.items()):
        if slot not in seen and (norm_serial(info.get("serial")) in serials or slot.startswith("bus/")):
            del known[slot]   # same drive, now seen under another name
        elif slot not in seen:
            h["drives"].append(dict(info, slot=slot, state="Missing", ok=2, problems=["not seen since %s" % clock(
                info.get("last_seen", 0), date=True)]))
    for d in h["drives"]:
        if d["state"] != "Missing":
            known[d["slot"]] = {"model": d.get("model"), "serial": d.get("serial"), "size": d.get("size"),
                                "media": d.get("media"), "last_seen": h["time"]}
    try:
        os.makedirs(os.path.dirname(KNOWN_DRIVES_FILE), exist_ok=True)
        with open(KNOWN_DRIVES_FILE, "w") as f:
            json.dump(known, f)
    except OSError:
        pass


def write_health(path):
    h = collect_health()
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    tmp = path + ".tmp"
    with open(tmp, "w") as f:
        json.dump(h, f)
    os.chmod(tmp, 0o644)
    os.replace(tmp, path)
    return h


_health_cache = [None, None]   # (mtime, data)


def read_health(path=HEALTH_FILE):
    """The last health check, or None if it was never set up."""
    try:
        m = os.path.getmtime(path)
    except OSError:
        return None
    if _health_cache[0] != m:
        try:
            with open(path) as f:
                _health_cache[:] = [m, json.load(f)]
        except (OSError, ValueError):
            return None
    h = dict(_health_cache[1])
    h["age_seconds"] = int(time.time() - (h.get("time") or m))
    return h


# ---------------------------------------------------------------- services and updates
class SystemWatcher:
    """Failed systemd services (every 30 s) and pending apt updates (when the
    package lists change, at most every 10 minutes), polled in the background
    so a slow apt check never holds up a reading."""

    def __init__(self):
        self.data = None
        self.lock = threading.Lock()
        self.apt_key = None
        self.apt = {}
        self.apt_at = 0
        self.enabled = bool(shutil.which("systemctl") or os.path.exists("/usr/lib/update-notifier/apt-check"))

    def start(self):
        if self.enabled:
            t = threading.Thread(target=self.loop, name="system")
            t.daemon = True
            t.start()
        return self

    def loop(self):
        while True:
            try:
                self.poll()
            except Exception as e:  # never stop the readings
                with self.lock:
                    self.data = {"errors": ["services/updates: %s" % e]}
            time.sleep(30)

    def poll(self):
        out = {"failed_units": [], "errors": []}
        if shutil.which("systemctl"):
            txt, err = run_json(["systemctl", "list-units", "--state=failed", "--all", "--no-legend", "--plain", "--no-pager"], timeout=20)
            if err:
                out["errors"].append(err)
            for line in (txt or "").splitlines():
                parts = line.split(None, 4)
                if len(parts) >= 4 and parts[0] != "●":
                    out["failed_units"].append({"unit": parts[0], "sub": parts[3],
                                                "description": parts[4] if len(parts) > 4 else ""})
        out.update(self.updates())
        rr = "/var/run/reboot-required"
        out["reboot_required"] = os.path.exists(rr)
        if out["reboot_required"]:
            pk = read(rr + ".pkgs") or ""
            out["reboot_pkgs"] = sorted(set(pk.split()))
            try:
                out["reboot_since"] = int(os.path.getmtime(rr))
            except OSError:
                pass
        with self.lock:
            self.data = out

    def updates(self):
        # Recount only when the package lists or installed packages changed.
        stamps = []
        for p in ("/var/lib/dpkg/status", "/var/lib/apt/lists", "/var/lib/apt/periodic/update-success-stamp"):
            try:
                stamps.append(os.path.getmtime(p))
            except OSError:
                stamps.append(None)
        if stamps != self.apt_key or time.time() - self.apt_at > 6 * 3600:
            if time.time() - self.apt_at >= 600 or self.apt_key is None:
                self.apt_key, self.apt_at = stamps, time.time()
                self.apt = count_updates()
        res = dict(self.apt)
        if stamps[2]:
            res["apt_checked"] = int(stamps[2])
        elif stamps[1]:
            res["apt_checked"] = int(stamps[1])
        return res

    def snapshot(self):
        with self.lock:
            return dict(self.data) if self.data is not None else None


def count_updates():
    """Pending updates and how many are security fixes, like Ubuntu's login message."""
    chk = "/usr/lib/update-notifier/apt-check"
    if os.path.exists(chk):
        try:
            p = subprocess.run([chk], stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                               universal_newlines=True, timeout=120)
            m = re.match(r"\s*(\d+);(\d+)", p.stderr or "")
            if m:
                return {"updates": int(m.group(1)), "security_updates": int(m.group(2))}
        except (OSError, subprocess.SubprocessError):
            pass
    if shutil.which("apt"):
        txt, err = run_json(["apt", "list", "--upgradable"], timeout=120, any_exit=True)
        lines = [l for l in (txt or "").splitlines() if "/" in l and "[upgradable" in l]
        return {"updates": len(lines), "security_updates": sum(1 for l in lines if "-security" in l)}
    return {}


UPG_RE = re.compile(r"^(\S+?)/(\S+)\s+(\S+)\s+\S+\s+\[upgradable from: ([^\]]+)\]")


def list_upgradable():
    """The packages waiting to be updated, for the app's Updates window."""
    out = {"packages": [], "reboot_required": os.path.exists("/var/run/reboot-required")}
    if not shutil.which("apt"):
        out["error"] = "apt is not available"
        return out
    txt, err = run_json(["apt", "list", "--upgradable"], timeout=120, any_exit=True)
    for line in (txt or "").splitlines():
        m = UPG_RE.match(line.strip())
        if m:
            out["packages"].append({"name": m.group(1), "to": m.group(3), "from": m.group(4),
                                    "security": "-security" in m.group(2)})
    return out


# ---------------------------------------------------------------- IPMI (iDRAC): fans, power, board sensors
# Reading the BMC needs root and /dev/ipmi0, so a small root service
# (serverperf-ipmi, set up by install.sh) runs "--ipmi-loop" and writes
# IPMI_FILE every 20 s; every normal reading includes it.
IPMI_FILE = "/var/lib/serverperf/ipmi.json"
IPMI_SEVERITY = {"ok": 0, "nc": 1, "cr": 2, "nr": 2}


def ipmi_read():
    out = {"time": int(time.time()), "fans": [], "temps": [], "power_watts": None, "other": [], "errors": []}
    if not shutil.which("ipmitool"):
        out["errors"].append("ipmitool is not installed")
        return out
    txt, err = run_json(["ipmitool", "-c", "sdr", "list", "full"], timeout=60, any_exit=True)
    if not txt:
        out["errors"].append(err or "ipmitool gave no sensors")
        return out
    seen = {}
    for line in txt.splitlines():
        parts = [p.strip() for p in line.split(",")]
        if len(parts) < 4:
            continue
        name, value, unit, status = parts[0], parts[1], parts[2], parts[3].lower()
        if status == "ns":
            continue        # no reading (absent PSU, empty slot)
        try:
            v = float(value)
        except ValueError:
            continue
        n = seen.get(name, 0) + 1   # Dell repeats names like "Temp"
        seen[name] = n
        if n > 1:
            name = "%s %d" % (name, n)
        s = {"name": name, "value": v, "unit": unit, "status": status, "ok": IPMI_SEVERITY.get(status, 0)}
        u = unit.lower()
        if u == "rpm":
            out["fans"].append(dict(s, rpm=int(v)))
        elif "degrees c" in u:
            out["temps"].append(dict(s, celsius=v))
        elif u == "watts" and out["power_watts"] is None and re.search(r"pwr|power|system level", name, re.I):
            out["power_watts"] = v
            out["other"].append(s)
        else:
            out["other"].append(s)
    try:
        out["psus"], out["psu_redundancy"] = ipmi_psus()
    except Exception as e:  # never lose the fan readings over this
        out["errors"].append("power supplies: %s" % e)
    if out["power_watts"] is None:
        txt, _ = run_json(["ipmitool", "dcmi", "power", "reading"], timeout=30, any_exit=True)
        m = re.search(r"Instantaneous power reading:\s*([\d.]+)\s*Watts", txt or "")
        if m:
            out["power_watts"] = float(m.group(1))
    return out


PSU_BAD = re.compile(r"failure|fail\b|predictive|input lost|ac lost|out-of-range|out of range|config(uration)? error|inactive", re.I)
PSU_CRIT = re.compile(r"failure detected|power supply fail", re.I)


def parse_psus(txt):
    """'ipmitool sdr type "Power Supply"' lines -> (power supplies, redundancy).
    Dell names every supply "Status" and tells them apart by entity 10.N; the
    iDRAC keeps these sensors at "ok" even with a cord pulled, so the state
    comes from the event text ("Presence detected, Power Supply AC lost")."""
    psus, red = [], None
    for line in (txt or "").splitlines():
        parts = [p.strip() for p in line.split("|", 4)]
        if len(parts) < 5:
            continue
        name, status, entity, text = parts[0], parts[2].lower(), parts[3], parts[4]
        if status == "ns" and not text:
            continue
        if re.search(r"redundan", name + " " + text, re.I) and not entity.startswith("10."):
            lost = bool(re.search(r"lost|degraded|insufficient", text, re.I))
            red = {"name": name, "text": text or "", "ok": 1 if lost else 0}
            continue
        if not entity.startswith("10."):
            continue
        n = entity.split(".", 1)[1]
        absent = not re.search(r"presence detected", text, re.I)
        ok = 2 if PSU_CRIT.search(text) else 1 if (PSU_BAD.search(text) or absent) else 0
        psus.append({"name": "PSU " + n, "text": text or "not present", "present": not absent, "ok": ok,
                     "ac_lost": bool(re.search(r"ac lost|input lost", text, re.I))})
    return psus, red


def ipmi_psus():
    txt, err = run_json(["ipmitool", "sdr", "type", "Power Supply"], timeout=30, any_exit=True)
    if not txt and err:
        raise RuntimeError(err)
    return parse_psus(txt)


def bmc_address():
    """The iDRAC / BMC network address, so the app can offer power-on when the server is off."""
    for ch in ("1", "2", "8"):
        try:
            p = subprocess.run(["ipmitool", "lan", "print", ch], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                               universal_newlines=True, timeout=20)
        except (OSError, subprocess.SubprocessError):
            return None
        m = re.search(r"^IP Address\s+:\s*(\d+\.\d+\.\d+\.\d+)", p.stdout or "", re.M)
        if m and m.group(1) != "0.0.0.0":
            return m.group(1)
    return None


def ipmi_loop(path, interval=20):
    os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
    bmc, n = None, 0
    while True:
        start = time.time()
        if n % 30 == 0 and shutil.which("ipmitool"):
            bmc = bmc_address() or bmc
        n += 1
        try:
            data = ipmi_read()
        except Exception as e:
            data = {"time": int(time.time()), "errors": ["ipmi: %s" % e]}
        if bmc:
            data["bmc_ip"] = bmc
        tmp = path + ".tmp"
        with open(tmp, "w") as f:
            json.dump(data, f)
        os.chmod(tmp, 0o644)
        os.replace(tmp, path)
        time.sleep(max(1.0, interval - (time.time() - start)))


_ipmi_cache = [None, None]


def read_ipmi(path=IPMI_FILE):
    try:
        m = os.path.getmtime(path)
    except OSError:
        return None
    if _ipmi_cache[0] != m:
        try:
            with open(path) as f:
                _ipmi_cache[:] = [m, json.load(f)]
        except (OSError, ValueError):
            return None
    d = dict(_ipmi_cache[1])
    d["age_seconds"] = int(time.time() - (d.get("time") or m))
    return d


def summarize_ipmi(ip, put):
    for f in ip.get("fans") or []:
        put("fan:" + f["name"], f.get("rpm"))
    for t in ip.get("temps") or []:
        put("ipmi_temp:" + t["name"], t.get("celsius"))
    put("power", ip.get("power_watts"))
    for s in (ip.get("fans") or []) + (ip.get("temps") or []) + (ip.get("other") or []):
        k = "ipmi_status:" + s["name"]
        put(k, s.get("ok"))
        HEALTH_TEXT[k] = "%s reads %s %s (%s, per the iDRAC)" % (
            s["name"], ("%g" % s["value"]), s.get("unit", ""), {1: "warning", 2: "critical"}.get(s.get("ok"), "ok"))
    psus = ip.get("psus") or []
    for p in psus:
        k = "psu:" + p["name"]
        put(k, p.get("ok"))
        HEALTH_TEXT[k] = "%s: %s" % (p["name"], "power cord unplugged or no power at its outlet (%s)" % p["text"]
                                     if p.get("ac_lost") else p["text"])
    red = ip.get("psu_redundancy")
    if red and len([p for p in psus if p.get("present")]) > 1:
        put("psu_redundancy", red.get("ok"))
        HEALTH_TEXT["psu_redundancy"] = "Power supply redundancy lost: the server is running on one power supply"
    if ip.get("age_seconds") is not None:
        put("ipmi_age", ip["age_seconds"])
        HEALTH_TEXT["ipmi_age"] = "Fan and power readings stopped %d min ago (is serverperf-ipmi running?)" % (ip["age_seconds"] // 60)


# ---------------------------------------------------------------- UPS (Network UPS Tools)
# A UPS is read through NUT's upsc, which any user may run against the local
# upsd. The shutdown itself is done by NUT's upsmon (root), which calls
# "serverperf-admin ups-shutdown" when the battery reaches the limits that
# "serverperf-admin ups-setup / ups-settings" wrote into /etc/nut/ups.conf.
UPS_CONFIG = "/etc/serverperf/ups.json"
UPS_FLAGS = {
    "OL": "on mains power", "OB": "on battery", "LB": "battery low", "HB": "battery high",
    "RB": "battery needs replacing", "CHRG": "charging", "DISCHRG": "discharging", "BYPASS": "on bypass",
    "CAL": "calibrating", "OFF": "output off", "OVER": "overloaded", "TRIM": "lowering high mains voltage",
    "BOOST": "raising low mains voltage", "FSD": "shutting down",
}
_ups_cache = {"names": None, "names_at": 0, "monitor": None, "monitor_at": 0}


def _num(v):
    try:
        return float(v)
    except (TypeError, ValueError):
        return None


def parse_upsc(txt):
    vals = {}
    for line in (txt or "").splitlines():
        k, sep, v = line.partition(": ")
        if sep and re.match(r"^[a-z0-9_.]+$", k):
            vals[k] = v.strip()
    return vals


def ups_unit(name, vals):
    flags = (vals.get("ups.status") or "").split()
    get = lambda *ks: next((vals[k] for k in ks if vals.get(k)), None)
    load = _num(vals.get("ups.load"))
    watts = _num(vals.get("ups.realpower"))
    nominal = _num(get("ups.realpower.nominal"))
    estimated = False
    if watts is None and load is not None and nominal:
        watts, estimated = load * nominal / 100.0, True
    u = {
        "name": name,
        "model": " ".join(x for x in (get("device.mfr", "ups.mfr"), get("device.model", "ups.model")) if x) or name,
        "status": " ".join(flags),
        "status_text": ", ".join(UPS_FLAGS.get(f, f) for f in flags),
        "on_battery": "OB" in flags,
        "low_battery": "LB" in flags,
        "replace_battery": "RB" in flags,
        "overloaded": "OVER" in flags,
        "charging": "CHRG" in flags,
        "shutting_down": "FSD" in flags,
        "charge_percent": _num(vals.get("battery.charge")),
        "runtime_seconds": _num(vals.get("battery.runtime")),
        "load_percent": load,
        "power_watts": watts,
        "power_estimated": estimated,
        "nominal_watts": nominal,
        "input_voltage": _num(vals.get("input.voltage")),
        "output_voltage": _num(vals.get("output.voltage")),
        "battery_voltage": _num(vals.get("battery.voltage")),
        "charge_low": _num(vals.get("battery.charge.low")),
        "runtime_low": _num(vals.get("battery.runtime.low")),
        "test_result": vals.get("ups.test.result"),
        "battery_date": get("battery.mfr.date", "battery.date"),
        "driver": vals.get("driver.name"),
    }
    return u


def ups_section():
    """Every UPS the local NUT server knows, or None when NUT isn't installed."""
    upsc = find_exe("upsc")
    cfg = None
    try:
        with open(UPS_CONFIG) as f:
            cfg = json.load(f)
    except (OSError, ValueError):
        pass
    if not upsc and cfg is None:
        return None
    out = {"units": [], "errors": [], "shutdown": cfg if isinstance(cfg, dict) else {"managed": False}}
    if not upsc:
        out["errors"].append("NUT (upsc) is not installed")
        return out
    now = time.time()
    c = _ups_cache
    if c["names"] is None or now - c["names_at"] > 60:
        txt, err = run_json([upsc, "-l", "localhost"], timeout=10)
        c["names_at"] = now
        c["names"] = [n.strip() for n in (txt or "").splitlines() if re.match(r"^[A-Za-z0-9_.-]+$", n.strip())]
        c["names_err"] = None if txt is not None else (err or "upsd is not answering")
    if c.get("names_err"):
        out["errors"].append(c["names_err"])
    for n in c["names"]:
        txt, err = run_json([upsc, n + "@localhost"], timeout=10)
        if txt is None:
            out["units"].append({"name": n, "model": n, "error": (err or "no answer").replace(upsc + ": ", ""), "lost": True})
            continue
        out["units"].append(ups_unit(n, parse_upsc(txt)))
    if now - c["monitor_at"] > 60:
        c["monitor_at"] = now
        state = None
        if shutil.which("systemctl"):
            txt, _ = run_json(["systemctl", "is-active", "nut-monitor.service"], timeout=10, any_exit=True)
            state = (txt or "").strip() or None
        c["monitor"] = state
    out["monitor"] = c["monitor"]
    return out


def _mins(sec):
    if sec is None:
        return "?"
    return "%d min" % round(sec / 60.0) if sec >= 60 else "%d s" % sec


def summarize_ups(up, put):
    for u in up.get("units") or []:
        n = u["name"]
        if u.get("lost"):
            put("ups_lost:" + n, 1)
            HEALTH_TEXT["ups_lost:" + n] = "Lost contact with UPS %s (%s). Is its USB cable plugged in?" % (n, u.get("error"))
            continue
        put("ups_lost:" + n, 0)
        put("ups_charge:" + n, u.get("charge_percent"))
        put("ups_runtime:" + n, u.get("runtime_seconds"))
        put("ups_load:" + n, u.get("load_percent"))
        put("ups_power:" + n, u.get("power_watts"))
        put("ups_input_v:" + n, u.get("input_voltage"))
        left = "battery %s, about %s left" % (
            "?" if u.get("charge_percent") is None else "%.0f%%" % u["charge_percent"], _mins(u.get("runtime_seconds")))
        put("ups_on_battery:" + n, 1 if u.get("on_battery") else 0)
        HEALTH_TEXT["ups_on_battery:" + n] = "Power outage: UPS %s is running on battery (%s)" % (u.get("model"), left)
        put("ups_low_battery:" + n, 1 if u.get("low_battery") else 0)
        sd = up.get("shutdown") or {}
        HEALTH_TEXT["ups_low_battery:" + n] = "UPS %s battery is low (%s)%s" % (
            u.get("model"), left, ": shutting the server down now" if sd.get("managed") or u.get("shutting_down") else "")
        put("ups_replace_battery:" + n, 1 if u.get("replace_battery") else 0)
        HEALTH_TEXT["ups_replace_battery:" + n] = "UPS %s says its battery needs replacing" % u.get("model")
        put("ups_overload:" + n, 1 if u.get("overloaded") else 0)
        HEALTH_TEXT["ups_overload:" + n] = "UPS %s is overloaded (load %s)" % (
            u.get("model"), "?" if u.get("load_percent") is None else "%.0f%%" % u["load_percent"])


# ---------------------------------------------------------------- services list
ADMIN_HELPER = "/usr/local/lib/serverperf/serverperf-admin"


def list_services():
    """Every loaded systemd service with its state, for the app's Services window.
    Reading this needs no root; changing one goes through serverperf-admin."""
    out = {"services": [], "controls": os.path.exists(ADMIN_HELPER)}
    try:
        p = subprocess.run(["systemctl", "list-units", "--type=service", "--all", "--plain", "--no-legend", "--no-pager"],
                           stdout=subprocess.PIPE, stderr=subprocess.PIPE, universal_newlines=True, timeout=20)
    except (OSError, subprocess.SubprocessError) as e:
        out["error"] = str(e)
        return out
    for line in p.stdout.splitlines():
        parts = line.lstrip("\u25cf* ").split(None, 4)
        if len(parts) < 4 or not parts[0].endswith(".service"):
            continue
        out["services"].append({"unit": parts[0], "load": parts[1], "active": parts[2], "sub": parts[3],
                                "description": parts[4] if len(parts) > 4 else ""})
    return out


# ---------------------------------------------------------------- new instances
# Presets for the app's New instance form: (label, image, kind, cpu, mem GiB, disk GiB, desktop)
IMAGE_PRESETS = [
    ("Ubuntu 24.04 Desktop (VM with remote desktop)", "images:ubuntu/24.04/desktop", "vm", 4, 8, 40, True),
    ("Ubuntu 24.04 LTS", "images:ubuntu/24.04", "container", 2, 2, 0, False),
    ("Ubuntu 22.04 LTS", "images:ubuntu/22.04", "container", 2, 2, 0, False),
    ("Debian 12", "images:debian/12", "container", 2, 2, 0, False),
    ("Fedora 41", "images:fedora/41", "container", 2, 2, 0, False),
    ("Alpine 3.20", "images:alpine/3.20", "container", 1, 1, 0, False),
    ("Arch Linux", "images:archlinux", "container", 2, 2, 0, False),
]
IMAGE_RE = re.compile(r"^[A-Za-z0-9-]{1,40}:[A-Za-z0-9._/-]{1,100}$")
POOL_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$")
USER_RE = re.compile(r"^[a-z_][a-z0-9_-]{0,31}$")
INST_NAME_RE = re.compile(r"^[A-Za-z][A-Za-z0-9-]{0,62}$")


def incus_options():
    """Storage pools, profiles and image presets for the New instance form."""
    out = {"pools": [], "profiles": [], "default_pool": None,
           "presets": [{"label": p[0], "image": p[1], "type": p[2], "cpu": p[3], "memory_gib": p[4],
                        "disk_gib": p[5], "desktop": p[6]} for p in IMAGE_PRESETS]}
    exe = shutil.which("incus")
    if not exe:
        out["error"] = "incus is not installed"
        return out
    txt, err = run_json([exe, "storage", "list", "--format", "json"])
    if err:
        out["error"] = err
    try:
        for p in json.loads(txt or "[]"):
            out["pools"].append({"name": p.get("name"), "driver": p.get("driver")})
    except ValueError:
        pass
    txt, err = run_json([exe, "profile", "list", "--format", "json"])
    try:
        for p in json.loads(txt or "[]"):
            out["profiles"].append(p.get("name"))
            if p.get("name") == "default":
                root = (p.get("devices") or {}).get("root") or {}
                out["default_pool"] = root.get("pool")
    except ValueError:
        pass
    return out


def emit(obj):
    """Print one JSON line; keep going quietly if the app has gone away."""
    try:
        sys.stdout.write(json.dumps(obj, separators=(",", ":")) + "\n")
        sys.stdout.flush()
    except (OSError, ValueError):
        pass


def stream_cmd(cmd, stdin_text=None):
    """Run cmd, emitting its output as {"line": ...} (progress bars split on CR). Returns the exit code."""
    p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                         stdin=subprocess.PIPE if stdin_text is not None else subprocess.DEVNULL, start_new_session=True)
    if stdin_text is not None:
        try:
            p.stdin.write(stdin_text.encode())
            p.stdin.close()
        except OSError:
            pass
    buf, last, last_t = b"", None, 0.0
    while True:
        chunk = p.stdout.read1(4096)
        if not chunk:
            break
        buf += chunk
        parts = re.split(rb"[\r\n]", buf)
        buf = parts.pop()
        for part in parts:
            line = part.decode("utf-8", "replace").strip()
            if not line or line == last:
                continue
            # Progress bars repeat many times a second: pass on at most 2 a second.
            if last and line[:20] == last[:20] and time.time() - last_t < 0.5:
                continue
            last, last_t = line, time.time()
            emit({"line": line})
    if buf.strip():
        emit({"line": buf.decode("utf-8", "replace").strip()})
    return p.wait()


DESKTOP_SCRIPT = r"""set -e
export DEBIAN_FRONTEND=noninteractive
U=__USER__
echo "Waiting for the network inside the VM ..."
ok=0
for i in $(seq 1 36); do
  if getent hosts archive.ubuntu.com >/dev/null 2>&1; then ok=1; break; fi
  sleep 5
done
if [ "$ok" = 0 ]; then
  echo "NETWORK PROBLEM: the VM still can't look up archive.ubuntu.com after 3 minutes, so it can't download xrdp."
  echo "--- its addresses:"; ip -4 -br addr 2>&1 || true
  echo "--- its routes:"; ip route 2>&1 || true
  echo "--- its DNS servers:"; (resolvectl dns 2>/dev/null || grep nameserver /etc/resolv.conf) 2>&1 || true
  if ping -c1 -W3 1.1.1.1 >/dev/null 2>&1; then echo "--- 1.1.1.1 answers, so the way out works and only DNS (name lookups) is broken."
  else echo "--- 1.1.1.1 doesn't answer either, so the VM has no way out to the internet at all."; fi
  exit 3
fi
echo "Network OK. Waiting for the system inside to finish starting ..."
for i in $(seq 1 60); do
  if ! pgrep -x apt-get >/dev/null && ! pgrep -f unattended-upgrade >/dev/null && ! pgrep -x dpkg >/dev/null; then break; fi
  sleep 5
done
if ! id "$U" >/dev/null 2>&1; then
  echo "Creating user $U"
  useradd -m -s /bin/bash -G sudo "$U"
fi
chpasswd <<'SERVERPERF_PW_END'
__USER__:__PASSWORD__
SERVERPERF_PW_END
echo "Installing xrdp (the Remote Desktop server) ..."
apt-get update
apt-get install -y -o DPkg::Lock::Timeout=300 xrdp
# fuse3: lets xrdp show the PC's shared drives (~/thinclient_drives) and paste files copied on the PC
apt-get install -y -o DPkg::Lock::Timeout=300 fuse3 || echo "(fuse3 didn't install; copying files and shared drives won't work)"
# spice-vdagent: copy and paste (and screen resizing) in the server's VGA console viewer too
apt-get install -y -o DPkg::Lock::Timeout=300 spice-vdagent || echo "(spice-vdagent didn't install; the VGA console just won't share the clipboard)"
adduser xrdp ssl-cert >/dev/null 2>&1 || true
H=$(getent passwd "$U" | cut -d: -f6)
printf '%s\n' 'export GNOME_SHELL_SESSION_MODE=ubuntu' 'export XDG_CURRENT_DESKTOP=ubuntu:GNOME' \
  'export XDG_CONFIG_DIRS=/etc/xdg/xdg-ubuntu:/etc/xdg' > "$H/.xsessionrc"
chown "$U:$U" "$H/.xsessionrc"
mkdir -p /etc/polkit-1/rules.d
printf '%s\n' 'polkit.addRule(function(action, subject) {' \
  '  if ((action.id.indexOf("org.freedesktop.color-manager.") == 0 ||' \
  '       action.id == "org.freedesktop.packagekit.system-sources-refresh") && subject.isInGroup("sudo")) {' \
  '    return polkit.Result.YES;' '  }' '});' > /etc/polkit-1/rules.d/45-serverperf-rdp.rules
# Speed: no GPU in the VM, so window effects are drawn by the CPU and every changed pixel goes over Remote Desktop.
# XFCE: turn off its compositor (shadows, fades) at sign-in. GNOME: turn off animations for this user.
printf '%s\n' '[Desktop Entry]' 'Type=Application' 'Name=ServerPerf: no compositor over Remote Desktop' \
  'Exec=sh -c "xfconf-query -c xfwm4 -p /general/use_compositing -s false 2>/dev/null || true"' \
  'OnlyShowIn=XFCE;' 'NoDisplay=true' > /etc/xdg/autostart/serverperf-xfwm-no-compositor.desktop
printf '%s\n' '[Desktop Entry]' 'Type=Application' 'Name=ServerPerf: no animations over Remote Desktop' \
  'Exec=sh -c "gsettings set org.gnome.desktop.interface enable-animations false 2>/dev/null || true"' \
  'OnlyShowIn=GNOME;' 'NoDisplay=true' > /etc/xdg/autostart/serverperf-gnome-no-animations.desktop
systemctl enable xrdp >/dev/null 2>&1 || true
systemctl restart xrdp
echo "Remote Desktop is ready: sign in as $U"
"""


def launch_instance(spec):
    """Create and start an Incus instance from the app's form; optionally set up remote desktop.
    spec comes on stdin as JSON so the desktop password never shows in a process list."""
    import signal
    signal.signal(signal.SIGHUP, signal.SIG_IGN)
    exe = shutil.which("incus")
    if not exe:
        return {"ok": False, "message": "incus is not installed"}
    name = str(spec.get("name") or "")
    image = str(spec.get("image") or "")
    kind = spec.get("type")
    pool = spec.get("pool") or None
    try:
        cpu = int(spec.get("cpu") or 0)
        mem = int(spec.get("memory_gib") or 0)
        disk = int(spec.get("disk_gib") or 0)
    except (TypeError, ValueError):
        return {"ok": False, "message": "CPU, memory and disk must be whole numbers"}
    if not INST_NAME_RE.match(name):
        return {"ok": False, "message": "the name may use letters, digits and dashes, and must start with a letter"}
    if not IMAGE_RE.match(image):
        return {"ok": False, "message": "bad image name (like images:ubuntu/24.04)"}
    if kind not in ("vm", "container"):
        return {"ok": False, "message": "type must be vm or container"}
    if not (0 <= cpu <= 256 and 0 <= mem <= 4096 and 0 <= disk <= 100000):
        return {"ok": False, "message": "CPU, memory or disk is out of range"}
    if pool and not POOL_RE.match(pool):
        return {"ok": False, "message": "bad storage pool name"}
    desktop = spec.get("desktop") or None
    u = pw = None
    if desktop:
        u, pw = str(desktop.get("user") or ""), str(desktop.get("password") or "")
        if not USER_RE.match(u) or u in ("root", "ubuntu", "xrdp"):
            return {"ok": False, "message": "pick a lower-case user name for the desktop (not root or ubuntu)"}
        if len(pw) < 6 or "\n" in pw or "\r" in pw or "\0" in pw:
            return {"ok": False, "message": "the desktop password needs at least 6 characters, on one line"}
        if kind != "vm":
            return {"ok": False, "message": "remote desktop setup needs a VM"}

    cmd = [exe, "launch", image, name]
    if kind == "vm":
        cmd.append("--vm")
    if cpu:
        cmd += ["-c", "limits.cpu=%d" % cpu]
    if mem:
        cmd += ["-c", "limits.memory=%dGiB" % mem]
    if pool:
        cmd += ["-s", pool]
    if disk:
        cmd += ["-d", "root,size=%dGiB" % disk]
    emit({"line": "$ " + " ".join(cmd), "step": "Creating %s (downloading the image the first time)" % name})
    code = stream_cmd(cmd)
    if code != 0:
        return {"ok": False, "message": "incus launch failed (see the output above)"}
    if not desktop:
        return {"ok": True, "message": "%s is up" % name}

    return desktop_setup(name, desktop)


def network_hints():
    """Host-side clues for an instance with no internet."""
    hints = []
    if shutil.which("docker") or os.path.exists("/var/run/docker.sock"):
        hints.append("Docker is installed on this server. Docker sets the firewall to drop forwarded traffic, which "
                     "often cuts Incus VMs and containers off from the internet. The usual fix (as root): "
                     "iptables -I DOCKER-USER -i incusbr0 -j ACCEPT ; "
                     "iptables -I DOCKER-USER -o incusbr0 -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT")
    return hints


def desktop_setup(name, desktop):
    """Install xrdp and create the desktop user inside a running Incus VM. Safe to run again."""
    import signal
    signal.signal(signal.SIGHUP, signal.SIG_IGN)
    exe = shutil.which("incus")
    if not exe:
        return {"ok": False, "message": "incus is not installed"}
    if not INST_NAME_RE.match(name or ""):
        return {"ok": False, "message": "bad instance name"}
    if (desktop or {}).get("windows"):
        return desktop_setup_windows(exe, name, str((desktop or {}).get("user") or ""))
    u, pw = str((desktop or {}).get("user") or ""), str((desktop or {}).get("password") or "")
    if not USER_RE.match(u) or u in ("root", "ubuntu", "xrdp"):
        return {"ok": False, "message": "pick a lower-case user name for the desktop (not root or ubuntu)"}
    if len(pw) < 6 or "\n" in pw or "\r" in pw or "\0" in pw:
        return {"ok": False, "message": "the desktop password needs at least 6 characters, on one line"}
    emit({"line": "Waiting for %s to boot ..." % name, "step": "Waiting for %s to boot" % name})
    deadline = time.time() + 600
    while True:
        p = subprocess.run([exe, "exec", name, "--", "true"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        if p.returncode == 0:
            break
        if time.time() > deadline:
            return {"ok": False, "message": "%s didn't finish booting within 10 minutes (is it running?)" % name}
        time.sleep(5)
    emit({"line": "Setting up remote desktop inside %s ..." % name, "step": "Installing remote desktop (a few minutes)"})
    script = DESKTOP_SCRIPT.replace("__USER__", u).replace("__PASSWORD__", pw)
    code = stream_cmd([exe, "exec", name, "--", "bash", "-s"], stdin_text=script)
    if code == 3:
        for h in network_hints():
            emit({"line": "HINT: " + h})
        return {"ok": False, "message": "%s is running but has no working internet, so the desktop setup can't download xrdp. "
                "See the network details above. Once it's fixed, use Set up desktop on %s to try again." % (name, name)}
    if code != 0:
        return {"ok": False, "message": "%s is running, but the remote desktop setup failed (see the output above). "
                "Set up desktop on %s tries again." % (name, name)}
    run_json([exe, "config", "set", name, "user.serverperf.rdp_user=" + u])
    return {"ok": True, "message": "%s is ready. Open desktop signs in as %s" % (name, u), "rdp_user": u}


WIN_USER_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._@\\-]{0,63}$")
# PowerShell, sent base64-encoded so no quoting survives the trip through incus exec and cmd.
WIN_RDP_PS = ("Set-ItemProperty -Path 'HKLM:\\System\\CurrentControlSet\\Control\\Terminal Server' -Name fDenyTSConnections -Value 0; "
              "Enable-NetFirewallRule -Group '@FirewallAPI.dll,-28752'; "
              "Write-Output 'Remote Desktop is on'")


def desktop_setup_windows(exe, name, u):
    """Remote desktop for a Windows VM: Windows has its own Remote Desktop server, so nothing is installed.
    Turns it on through the incus agent when that runs; otherwise the user turns it on inside Windows.
    Either way the sign-in name is saved so the Desktop button appears."""
    if not WIN_USER_RE.match(u):
        return {"ok": False, "message": "type the Windows user name you sign in with (or your Microsoft account e-mail)"}
    emit({"line": "Checking for the incus agent inside %s ..." % name, "step": "Checking %s" % name})
    try:
        p = subprocess.run([exe, "exec", name, "--", "cmd", "/c", "ver"], stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                           universal_newlines=True, timeout=30)
        agent = p.returncode == 0 and "windows" in (p.stdout or "").lower()
    except (OSError, subprocess.SubprocessError):
        p, agent = None, False
    turned_on = False
    if agent:
        emit({"line": (p.stdout or "").strip()})
        emit({"line": "Turning on Remote Desktop and its firewall rule ...", "step": "Turning on Remote Desktop"})
        import base64
        enc = base64.b64encode(WIN_RDP_PS.encode("utf-16-le")).decode()
        code = stream_cmd([exe, "exec", name, "--", "powershell", "-NoProfile", "-NonInteractive", "-EncodedCommand", enc])
        turned_on = code == 0
        if not turned_on:
            emit({"line": "That didn't work (exit code %d); turn it on by hand as below." % code})
    else:
        emit({"line": "No incus agent answers inside %s, so Remote Desktop can't be turned on from here." % name})
    run_json([exe, "config", "set", name, "user.serverperf.rdp_user=" + u, "user.serverperf.os=windows"])
    if turned_on:
        return {"ok": True, "rdp_user": u, "message": "%s is ready. Open desktop signs in as %s with your Windows password" % (name, u)}
    return {"ok": True, "rdp_user": u, "message": "Saved. Inside Windows on %s, open Settings > System > Remote Desktop and turn it on "
            "(needs Windows Pro, Enterprise or Education). Then Open desktop signs in as %s" % (name, u)}


# ---------------------------------------------------------------- install agent / reporter
LINUX_AGENT_CMD = ("sudo mkdir -p /mnt/incus-agent && "
                   "(sudo mount -t 9p config /mnt/incus-agent 2>/dev/null || sudo mount -t virtiofs config /mnt/incus-agent) && "
                   "cd /mnt/incus-agent && sudo ./install.sh && cd / && sudo umount /mnt/incus-agent && "
                   "sudo systemctl start incus-agent && echo 'The incus agent is running.'")

# The reporter itself: a tiny web service inside Windows, run by Task Scheduler as SYSTEM at startup.
WIN_REPORTER_PS = r"""# ServerPerf reporter: answers http://THIS-VM:__PORT__/ with this VM's own CPU, memory, processes and disk use.
$ErrorActionPreference = 'Continue'
$epoch = [datetime]'1970-01-01'
$l = New-Object System.Net.HttpListener
$l.Prefixes.Add('http://+:__PORT__/')
$l.Start()
while ($l.IsListening) {
  $ctx = $l.GetContext()
  try {
    $os = Get-CimInstance Win32_OperatingSystem
    $cpu = (Get-CimInstance Win32_PerfFormattedData_PerfOS_Processor -Filter "Name='_Total'").PercentProcessorTime
    $used = 0; $size = 0
    foreach ($k in (Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3')) { $size += [double]$k.Size; $used += [double]$k.Size - [double]$k.FreeSpace }
    $o = [ordered]@{
      app = 'serverperf-reporter'; version = 1
      time = [int64]((Get-Date).ToUniversalTime() - $epoch).TotalSeconds
      cpu_percent = [double]$cpu
      mem_total_bytes = [int64]$os.TotalVisibleMemorySize * 1024
      mem_used_bytes = ([int64]$os.TotalVisibleMemorySize - [int64]$os.FreePhysicalMemory) * 1024
      processes = [int]$os.NumberOfProcesses
      disk_used_bytes = [int64]$used; disk_total_bytes = [int64]$size
      uptime_s = [int64]((Get-Date) - $os.LastBootUpTime).TotalSeconds
      computer = $env:COMPUTERNAME; windows = [string]$os.Caption
    }
    $b = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json $o -Compress))
    $ctx.Response.ContentType = 'application/json'
    $ctx.Response.ContentLength64 = $b.Length
    $ctx.Response.OutputStream.Write($b, 0, $b.Length)
  } catch { } finally { $ctx.Response.Close() }
}
"""

# Installs (or updates) the reporter. Wrapped in & { } so pasting it into a PowerShell window runs it
# as one block. The here-string markers must stay at the start of their lines.
WIN_REPORTER_INSTALL_PS = r"""& {
$ErrorActionPreference = 'Stop'
$p = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $p.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { Write-Host 'Run this in PowerShell as administrator (right-click Start > Terminal (Admin)).' -ForegroundColor Red; return }
$dir = Join-Path $env:ProgramData 'ServerPerf'
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$script = @'
__REPORTER__
'@
Set-Content -Path (Join-Path $dir 'reporter.ps1') -Value $script -Encoding UTF8
$act = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ('-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + (Join-Path $dir 'reporter.ps1') + '"')
$set = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName 'ServerPerf reporter' -Action $act -Trigger (New-ScheduledTaskTrigger -AtStartup) -Settings $set -User 'SYSTEM' -RunLevel Highest -Force | Out-Null
Get-NetFirewallRule -DisplayName 'ServerPerf reporter' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName 'ServerPerf reporter' -Direction Inbound -Protocol TCP -LocalPort __PORT__ -RemoteAddress LocalSubnet -Action Allow -Profile Any | Out-Null
Stop-ScheduledTask -TaskName 'ServerPerf reporter' -ErrorAction SilentlyContinue
Start-ScheduledTask -TaskName 'ServerPerf reporter'
Write-Host 'ServerPerf reporter installed. The app shows real numbers within a minute.' -ForegroundColor Green
# The incus agent too, when the server has attached its drive (it shows up after a restart of the VM).
$v = Get-Volume | Where-Object { $_.FileSystemLabel -eq 'incus-agent' -and $_.DriveLetter } | Select-Object -First 1
if ($v -and -not (Get-Service incus-agent -ErrorAction SilentlyContinue) -and (Test-Path "$($v.DriveLetter):\install.ps1")) {
  Write-Host 'Installing the incus agent from the incus-agent drive ...'
  try {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$($v.DriveLetter):\install.ps1"
    Set-Service incus-agent -StartupType Automatic -ErrorAction SilentlyContinue
    Start-Service incus-agent -ErrorAction SilentlyContinue
  } catch { Write-Host ('The incus agent did not install: ' + $_) -ForegroundColor Yellow }
}
}"""


def win_reporter_install_ps():
    rep = WIN_REPORTER_PS.replace("__PORT__", str(WIN_REPORTER_PORT)).strip()
    return WIN_REPORTER_INSTALL_PS.replace("__REPORTER__", rep).replace("__PORT__", str(WIN_REPORTER_PORT))


def agent_setup(name):
    """The Install agent button. Linux VMs: check the incus agent; if it's missing, hand back the one
    line to run inside the VM (the agent can't be put in from outside without it). Windows VMs: check
    the ServerPerf reporter; if missing, install it through the incus agent when one answers,
    otherwise hand back the PowerShell to paste inside Windows. Safe to run again (Check again)."""
    exe = find_exe("incus")
    if not exe:
        return {"ok": False, "message": "incus is not installed"}
    if not NAME_RE.match(name or ""):
        return {"ok": False, "message": "bad instance name"}
    proj, _, inst = name.rpartition("/")
    pa = ["--project", proj] if proj else []
    out, err = run_json([exe, "list", "^%s$" % re.escape(inst), "--format", "json"] + pa, timeout=30)
    try:
        info = next((x for x in json.loads(out or "[]") if x.get("name") == inst), None) if not err else None
    except ValueError:
        info = None
    if not info:
        return {"ok": False, "message": err or "%s not found" % name}
    if info.get("type") != "virtual-machine":
        return {"ok": False, "message": "%s is a container; containers don't need an agent" % name}
    if (info.get("status") or "").lower() != "running":
        return {"ok": False, "message": "start %s first" % name}
    cfg = info.get("expanded_config") or info.get("config") or {}
    windows = instance_os(cfg) == "windows"

    def exec_ok(args, timeout=20):
        try:
            p = subprocess.run([exe, "exec", inst] + pa + ["-T", "--"] + args, stdout=subprocess.PIPE,
                               stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, universal_newlines=True, timeout=timeout)
            return p.returncode == 0, (p.stdout or "").strip()
        except (OSError, subprocess.SubprocessError) as e:
            return False, str(e)

    if not windows:
        emit({"line": "Checking for the incus agent inside %s ..." % name, "step": "Checking %s" % name})
        ok, txt = exec_ok(["true"])
        if ok:
            return {"ok": True, "agent": True, "message": "The incus agent runs inside %s: full stats and the Shell button work." % name}
        emit({"line": txt or "no answer"})
        return {"ok": True, "agent": False, "os": "linux", "commands": LINUX_AGENT_CMD,
                "message": "The agent has to be installed from inside %s. Open a terminal there (Desktop button, SSH or the console), "
                           "paste the line below and type your password if asked. Then press Check again." % name}

    # Windows
    _guest_cache.clear()
    ipv4 = None
    for nic in ((info.get("state") or {}).get("network") or {}).values():
        for a in (nic or {}).get("addresses") or []:
            if ipv4 is None and a.get("family") == "inet" and a.get("scope") == "global":
                ipv4 = a.get("address")
    ipv4 = ipv4 or lease_ipv4(exe, info, cfg)
    emit({"line": "Asking the ServerPerf reporter inside %s (%s port %d) ..." % (name, ipv4 or "no address yet", WIN_REPORTER_PORT),
          "step": "Checking %s" % name})
    rep = guest_report(ipv4)
    if rep:
        return {"ok": True, "reporter": True, "message": "The ServerPerf reporter answers inside %s (%s): the card shows Windows' own memory, "
                "processes and disk use." % (name, rep.get("windows") or "Windows")}
    script = win_reporter_install_ps()
    emit({"line": "No answer. Checking for an incus agent to install it through ..."})
    ok, txt = exec_ok(["cmd", "/c", "ver"], timeout=15)
    if ok and "windows" in txt.lower():
        import base64
        emit({"line": txt})
        emit({"line": "Installing the reporter through the agent ...", "step": "Installing the reporter"})
        enc = base64.b64encode(script.encode("utf-16-le")).decode()
        code = stream_cmd([exe, "exec", inst] + pa + ["-T", "--", "powershell", "-NoProfile", "-NonInteractive",
                                                      "-ExecutionPolicy", "Bypass", "-EncodedCommand", enc])
        for _ in range(10):
            time.sleep(2)
            _guest_cache.clear()
            rep = guest_report(ipv4)
            if rep:
                return {"ok": True, "reporter": True, "message": "Installed. The reporter answers inside %s." % name}
        emit({"line": "Exit code %d, and the reporter doesn't answer yet." % code})
    else:
        emit({"line": "No incus agent answers inside %s, so the reporter is installed from inside Windows." % name})
    extra = ""
    if not has_agent_drive(info):
        # The incus agent's drive, for the Shell button. Windows sees it after the VM restarts;
        # the script below installs the agent from it when it's there.
        _, derr = run_json([exe, "config", "device", "add", inst, "agent", "disk", "source=agent:config"] + pa, timeout=60)
        emit({"line": "Attached the incus agent drive to %s%s" % (name, (": " + derr) if derr else ".")})
        if not derr:
            extra = (" The incus agent's drive is now attached too: after %s's next restart, running the script again also installs "
                     "the incus agent, so the server can run commands inside Windows (Set up desktop uses it)." % name)
    elif not ok:
        extra = " The incus agent's drive is attached; if Windows can't see it yet, restart %s and run the script again." % name
    return {"ok": True, "reporter": False, "os": "windows", "commands": script,
            "message": "Inside %s, open PowerShell as administrator (right-click Start > Terminal (Admin)), paste the script below "
                       "and press Enter. The Desktop button's remote desktop shares the clipboard. Then press Check again.%s" % (name, extra)}


# ---------------------------------------------------------------- instance controls
NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,62}(/[A-Za-z0-9][A-Za-z0-9._-]{0,62})?$")
INSTANCE_ACTIONS = ("start", "stop", "force-stop", "restart", "snapshot", "delete-snapshot", "restore-snapshot",
                    "delete", "rename", "set-limits", "snap-schedule", "rename-snapshot", "keep-snapshot")
LIMITS_RE = re.compile(r"^(cpu=\d{1,3})?(,?memory=\d{1,4})?(,?disk=\d{1,6})?$")


# ---------------------------------------------------------------- server tools
# What the app can use, grouped by topic. Each option says whether it is
# installed, whether it fits this machine, and how the admin helper installs it
# (serverperf-admin install-tool ID). The app lets the user pick.
def _pci_vendors():
    found = {}
    base = "/sys/bus/pci/devices"
    try:
        devs = os.listdir(base)
    except OSError:
        return found
    for d in devs:
        v = read(os.path.join(base, d, "vendor"), "").lower()
        c = read(os.path.join(base, d, "class"), "").lower()
        found.setdefault(v, []).append(c)
    return found


def _is_dell():
    return "dell" in read("/sys/class/dmi/id/sys_vendor", "").lower()


def old_nvidia_only():
    """True when every NVIDIA card is Kepler (2012-2014, like the Quadro K5200) or older. Current
    drivers don't support those, and Ubuntu's package for them now installs one that doesn't
    either, which can leave a desktop without a picture. Maxwell starts at device id 0x1340."""
    ids = []
    base = "/sys/bus/pci/devices"
    try:
        devs = os.listdir(base)
    except OSError:
        return False
    for d in devs:
        if read(os.path.join(base, d, "vendor"), "").lower() == "0x10de" and \
                read(os.path.join(base, d, "class"), "").startswith("0x03"):
            try:
                ids.append(int(read(os.path.join(base, d, "device"), ""), 16))
            except ValueError:
                pass
    return bool(ids) and max(ids) < 0x1340


def tools_report():
    pci = _pci_vendors()
    megaraid = os.path.isdir("/sys/bus/pci/drivers/megaraid_sas") and bool(
        [x for x in os.listdir("/sys/bus/pci/drivers/megaraid_sas") if x.startswith("0000:")])
    nvidia_gpu = any(c.startswith("0x03") for c in pci.get("0x10de", []))
    nvidia_old = nvidia_gpu and old_nvidia_only()
    bmc = any(os.path.exists(x) for x in ("/dev/ipmi0", "/dev/ipmi/0", "/dev/ipmidev/0")) or \
        os.path.isdir("/sys/module/ipmi_si") or _is_dell()
    raid_tool = next((t for t in RAID_TOOLS if (os.path.isabs(t) and os.access(t, os.X_OK)) or (not os.path.isabs(t) and find_exe(t))), None)
    apt = bool(find_exe("apt-get"))
    snap = bool(find_exe("snap"))

    def opt(oid, name, desc, installed, fits=True, why="", how="apt", note=""):
        return {"id": oid, "name": name, "desc": desc, "installed": bool(installed), "fits": bool(fits),
                "why": why, "how": how, "note": note,
                "can_install": (not installed) and fits and ((how == "apt" and apt) or (how == "snap" and snap) or how == "download")}

    topics = [
        {"id": "instances", "title": "VMs and containers", "pick": "any",
         "desc": "The Instances tab shows and controls these. Pick one or more.",
         "options": [
             opt("incus", "Incus", "System containers and full VMs, with snapshots. Needed for New VM and the Ubuntu desktop VM.",
                 find_exe("incus"), note="Adds you to the incus-admin group and sets up a basic storage pool and network if none exist."),
             opt("lxd", "LXD", "Canonical's container and VM manager (Incus started as a fork of it). Installed as a snap.",
                 lxd_cli(), how="snap", note="Adds you to the lxd group and runs a minimal lxd init. Don't install alongside Incus unless you mean to."),
             opt("docker", "Docker", "Application containers.", find_exe("docker"),
                 note="Adds you to the docker group. Docker blocks forwarded traffic, which can cut off Incus/LXD VMs from the internet; the app warns when that happens."),
             opt("podman", "Podman", "Docker-compatible containers without a daemon.", find_exe("podman")),
         ]},
        {"id": "disks", "title": "Disk and RAID health", "pick": "any",
         "desc": "Drive SMART data, plus RAID controller status where there is one.",
         "options": [
             opt("smartmontools", "smartmontools (smartctl)", "SMART health, temperature and wear for each drive.", find_exe("smartctl")),
             opt("perccli", "Dell PERCCLI", "RAID volumes, drive states and battery on Dell PERC / LSI MegaRAID controllers.",
                 raid_tool, fits=megaraid, why="" if megaraid else "No PERC / MegaRAID controller found",
                 how="download", note="Downloads PERCCLI 7.2313 from dl.dell.com (Dell's license applies), checks its fingerprint, and installs it to /opt/MegaRAID/perccli."),
             opt("storcli", "Broadcom StorCLI", "The same for non-Dell Broadcom / LSI MegaRAID cards.",
                 raid_tool, fits=megaraid, why="" if megaraid else "No MegaRAID controller found", how="manual",
                 note="Broadcom only offers it behind a license page: download StorCLI for Linux from broadcom.com, then install the .deb (or the .rpm with rpm2cpio). Either tool works; PERCCLI is the one for Dell servers."),
         ]},
        {"id": "gpu", "title": "GPU", "pick": "one",
         "desc": "NVIDIA cards need the driver's nvidia-smi. AMD and Intel GPUs work without anything extra.",
         "options": [
             opt("nvidia", "NVIDIA driver (recommended version)", "Installs the driver Ubuntu recommends for the card, which includes nvidia-smi. Needs a restart.",
                 find_exe("nvidia-smi"), fits=nvidia_gpu and not nvidia_old,
                 why="This card is too old for NVIDIA's current drivers; stay on the open driver (temperature and fan only)" if nvidia_old
                 else "" if nvidia_gpu else "No NVIDIA GPU found",
                 how="apt" if find_exe("ubuntu-drivers") or apt else "manual"),
         ]},
        {"id": "bmc", "title": "Fans and power (IPMI)", "pick": "one",
         "desc": "Fan speeds, power draw and board sensors from the server's management controller (iDRAC, iLO, BMC).",
         "options": [
             opt("ipmitool", "ipmitool", "Reads the management controller through the local IPMI interface.",
                 find_exe("ipmitool"), fits=bmc, why="" if bmc else "No IPMI interface found",
                 note="After it installs, run the server update command once so the fan and power reader service gets set up."),
         ]},
        {"id": "network", "title": "Network connections", "pick": "one",
         "desc": "The Network tab lists the server's own connections without anything extra. VM and container connections come from the kernel's connection tracking.",
         "options": [
             opt("conntrack", "conntrack", "Lists the connections VMs and containers make through this server, for the Network tab.",
                 find_exe("conntrack")),
         ]},
    ]
    return {"apt": apt, "snap": snap,
            "helper": os.path.exists("/usr/local/lib/serverperf/serverperf-admin"),
            "topics": topics}


# ---------------------------------------------------------------- backups
# Backup jobs are found by what they run, whatever the tool: systemd timers,
# cron lines and Incus/LXD snapshot schedules whose name or command mentions a
# backup tool. The root helper (serverperf-admin backup-run) uses the same rule.
BACKUP_RE = re.compile(r"backup|restic|borg|rsnapshot|duplicati|duplicity|timeshift|rclone|rsync|sanoid|syncoid|"
                       r"zfs\s+send|incus\s+export|lxc\s+export|vzdump|kopia|urbackup|bacula|bareos|veeam|autorestic|borgmatic|"
                       r"rdiff-backup|snapper|zrepl|pbs|proxmox-backup", re.I)
BACKUP_SKIP = {"dpkg-db-backup.timer"}   # Ubuntu's own copy of the package database, not a user backup
BACKUP_TOOLS = ["restic", "borg", "borgmatic", "autorestic", "kopia", "rsnapshot", "duplicati-cli", "duplicity", "timeshift",
                "rclone", "rsync", "sanoid", "syncoid", "rdiff-backup", "snapper", "zrepl", "urbackupclientctl",
                "proxmox-backup-client", "veeamconfig"]


def _tool_of(text):
    t = (text or "").lower()
    for name in ("borgmatic", "autorestic", "restic", "borg", "kopia", "rsnapshot", "duplicati", "duplicity", "timeshift",
                 "rclone", "syncoid", "sanoid", "zrepl", "rdiff-backup", "snapper", "proxmox-backup", "veeam", "urbackup",
                 "incus export", "lxc export", "zfs send", "vzdump", "rsync"):
        if name in t:
            return name
    return "script"


def _usec_to_epoch(v):
    """systemctl show gives timestamps like 'Sat 2026-12-06 03:00:01 UTC' (or n/a)."""
    v = (v or "").strip()
    if not v or v in ("n/a", "0"):
        return None
    for fmt in ("%a %Y-%m-%d %H:%M:%S %Z", "%a %Y-%m-%d %H:%M:%S"):
        try:
            parts = v.split()
            txt = " ".join(parts[:4]) if fmt.endswith("%Z") else " ".join(parts[:3])
            t = time.strptime(txt, fmt)
            # the zone in the text is the server's local zone (or UTC); mktime reads local time
            return int(calendar.timegm(t)) if parts[3:4] == ["UTC"] else int(time.mktime(t))
        except (ValueError, IndexError):
            continue
    return None


def _show(unit, props):
    out, _ = run_json(["systemctl", "show", unit, "-p", ",".join(props), "--no-pager"], timeout=20)
    d = {}
    for line in (out or "").splitlines():
        k, _, v = line.partition("=")
        d[k] = v
    return d


def _timer_jobs():
    jobs = []
    out, _ = run_json(["systemctl", "list-units", "--type=timer", "--all", "--plain", "--no-legend", "--no-pager"], timeout=20)
    timers = [l.split()[0] for l in (out or "").splitlines() if l.split()]
    out2, _ = run_json(["systemctl", "list-unit-files", "--type=timer", "--plain", "--no-legend", "--no-pager"], timeout=20)
    for l in (out2 or "").splitlines():
        if l.split() and l.split()[0] not in timers and "@" not in l.split()[0]:
            timers.append(l.split()[0])
    for t in timers:
        if t in BACKUP_SKIP:
            continue
        td = _show(t, ["Unit", "TimersCalendar", "TimersMonotonic", "LastTriggerUSec", "NextElapseUSecRealtime",
                       "ActiveState", "UnitFileState", "Description"])
        svc = td.get("Unit") or t[:-6] + ".service"
        sd = _show(svc, ["ExecStart", "Description", "Result", "ActiveState", "ExecMainStatus",
                         "ExecMainStartTimestamp", "ExecMainExitTimestamp", "User"])
        cmd = sd.get("ExecStart", "")
        m = re.search(r"argv\[\]=([^;]*)", cmd)
        cmd = m.group(1).strip() if m else cmd
        if not (BACKUP_RE.search(t) or BACKUP_RE.search(svc) or BACKUP_RE.search(cmd) or BACKUP_RE.search(sd.get("Description", ""))):
            continue
        cal = re.findall(r"OnCalendar=([^;]+)", td.get("TimersCalendar", ""))
        start, end = _usec_to_epoch(sd.get("ExecMainStartTimestamp")), _usec_to_epoch(sd.get("ExecMainExitTimestamp"))
        running = sd.get("ActiveState") in ("active", "activating")
        status = sd.get("ExecMainStatus", "")
        result = "running" if running else ("never" if not start else
                                            "success" if sd.get("Result") == "success" and status in ("0", "") else "failed")
        runs, output = unit_runs(svc)
        script = _script_text(cmd)
        targets = [target_info(x) for x in backup_targets(sd.get("Description", ""), cmd, script)]
        jobs.append({
            "schedule_text": "; ".join(calendar_text(c) for c in cal) if cal else "",
            "paused": td.get("ActiveState") != "active",
            "app_made": svc.startswith("serverperf-backup-"),
            "calendar": [c.strip() for c in cal],
            "runs": runs, "output": output, "targets": targets,
            "description": sd.get("Description", ""),
            "id": "timer:" + t, "kind": "timer", "name": sd.get("Description") or svc, "unit": svc, "timer": t,
            "tool": _tool_of(cmd + " " + svc), "command": cmd[:300], "user": sd.get("User") or "root",
            "schedule": ", ".join(c.strip() for c in cal) or ("every " + td.get("TimersMonotonic", "")[:60] if td.get("TimersMonotonic") else ""),
            "enabled": td.get("UnitFileState") == "enabled" or td.get("ActiveState") == "active",
            "last_start": start, "last_end": end if end and start and end >= start else None,
            "next_run": _usec_to_epoch(td.get("NextElapseUSecRealtime")),
            "result": result, "exit_code": status or None, "can_run": True,
        })
    return jobs


def _cron_lines():
    """(source, schedule, user, command) for every cron line we can read."""
    rows = []
    files = ["/etc/crontab"] + sorted(glob.glob("/etc/cron.d/*"))
    for f in files:
        try:
            for line in open(f, errors="replace"):
                line = line.strip()
                if not line or line.startswith("#") or re.match(r"^[A-Z_]+=", line):
                    continue
                parts = line.split(None, 6 if not line.startswith("@") else 2)
                if line.startswith("@") and len(parts) >= 3:
                    rows.append((f, parts[0], parts[1], parts[2]))
                elif len(parts) >= 7:
                    rows.append((f, " ".join(parts[:5]), parts[5], parts[6]))
        except OSError:
            continue
    for period in ("hourly", "daily", "weekly", "monthly"):
        for f in sorted(glob.glob("/etc/cron.%s/*" % period)):
            rows.append((f, "@" + period, "root", f))
    out, _ = run_json(["crontab", "-l"], timeout=10)
    me = os.environ.get("USER") or ""
    for line in (out or "").splitlines():
        line = line.strip()
        if not line or line.startswith("#") or re.match(r"^[A-Z_]+=", line):
            continue
        parts = line.split(None, 5 if not line.startswith("@") else 1)
        if line.startswith("@") and len(parts) >= 2:
            rows.append(("crontab of " + me, parts[0], me, parts[1]))
        elif len(parts) >= 6:
            rows.append(("crontab of " + me, " ".join(parts[:5]), me, parts[5]))
    return rows


def _cron_runs():
    """Last start time per cron command from the journal (needs the adm or systemd-journal group)."""
    out, _ = run_json(["journalctl", "-t", "CRON", "-t", "cron", "--since", "-8days", "-o", "short-unix", "--no-pager", "-q"], timeout=30)
    runs = []
    for line in (out or "").splitlines():
        m = re.match(r"^(\d+)(?:\.\d+)?\s+\S+\s+\S+:\s+\((\S+)\)\s+CMD\s+\((.*)\)\s*$", line)
        if m:
            runs.append((int(m.group(1)), m.group(3)))
    return runs


def _cron_jobs():
    jobs = []
    runs = None
    for src, sched, user, cmd in _cron_lines():
        if not (BACKUP_RE.search(cmd) or BACKUP_RE.search(src)):
            continue
        if "run-parts" in cmd and "/etc/cron." in cmd:
            continue
        if runs is None:
            runs = _cron_runs()
        key = cmd.strip()[:60]
        last = max((t for t, c in runs if key and c.strip().startswith(key)), default=None)
        if sched.startswith("@") and src.startswith("/etc/cron.") and last is None:
            last = None   # cron.daily etc. run through run-parts; their start shows as the run-parts line
        cron_expr = sched if not sched.startswith("@") or sched in CRON_AT else ""
        if sched in ("@hourly", "@daily", "@weekly", "@monthly") and src.startswith("/etc/cron."):
            cron_expr = ""   # run-parts times come from /etc/crontab or anacron; leave them out
        targets = [target_info(x) for x in backup_targets(cmd, _script_text(cmd if not src.startswith("/etc/cron.") or "/etc/cron.d/" in src else src))]
        jobs.append({
            "schedule_text": cron_text(sched) if not src.startswith("/etc/cron.") or "/etc/cron.d/" in src else
                             {"@hourly": "Every hour", "@daily": "Once a day", "@weekly": "Once a week", "@monthly": "Once a month"}.get(sched, sched),
            "next_run_calc": cron_next(cron_expr) if cron_expr else None,
            "runs": [{"start": t, "end": None, "ok": None} for t, c in sorted(runs) if key and c.strip().startswith(key)][-30:],
            "targets": targets,
            "id": "cron:%s:%s" % (src, key), "kind": "cron", "name": os.path.basename(src) if src.startswith("/etc/cron.") and "/etc/cron.d/" not in src else cmd[:80],
            "source": src, "tool": _tool_of(cmd + " " + src), "command": cmd[:300], "user": user,
            "schedule": sched, "enabled": True, "last_start": last, "last_end": None, "next_run": None,
            "result": "unknown" if last else "never seen", "exit_code": None, "can_run": False,
        })
        jobs[-1]["next_run"] = jobs[-1].pop("next_run_calc")
    return jobs


def _snapshot_schedules():
    """Incus / LXD instances with automatic snapshots (snapshots.schedule)."""
    jobs = []
    for exe, src in ((find_exe("incus"), "incus"), (lxd_cli(), "lxd")):
        if not exe:
            continue
        out, err = run_json([exe, "list", "--all-projects", "--format", "json"], timeout=60)
        if err:
            continue
        try:
            data = json.loads(out or "[]")
        except ValueError:
            continue
        for inst in data:
            cfg = inst.get("expanded_config") or {}
            sched = cfg.get("snapshots.schedule")
            if not sched:
                continue
            snaps = [sn for sn in (inst.get("snapshots") or []) if isinstance(sn, dict)]
            last = None
            for sn in snaps:
                t = _iso_epoch(sn.get("created_at"))
                if t and (last is None or t > last):
                    last = t
            name = inst.get("name") or "?"
            proj = inst.get("project")
            first = None
            for sn in snaps:
                t = _iso_epoch(sn.get("created_at"))
                if t and (first is None or t < first):
                    first = t
            sch = sched.strip()
            is_cron = len(sch.split()) == 5 or sch in CRON_AT
            status = (inst.get("status") or "").lower()
            when_stopped = str(cfg.get("snapshots.schedule.stopped", "false")).lower() == "true"
            jobs.append({
                "schedule_text": cron_text(sch) if is_cron else sch,
                "schedule_raw": sch, "expiry": cfg.get("snapshots.expiry") or "",
                "instance_status": status, "snapshots_when_stopped": when_stopped,
                "paused": status != "running" and not when_stopped,
                "oldest": first, "missed": bool(is_cron and status == "running" and (cron_prev(sch) or 0) > (last or 0) + 600
                                                and (cron_prev(sch) or 0) < time.time() - 600),
                "next_run_calc": cron_next(sch) if is_cron and (status == "running" or when_stopped) else None,
                "type": "vm" if inst.get("type") == "virtual-machine" else "container",
                "id": "%s-snap:%s" % (src, name), "kind": "snapshots", "name": "Snapshots of " + name, "instance": name if not proj or proj == "default" else "%s/%s" % (proj, name),
                "source": src, "tool": src + " snapshots", "command": "", "user": "",
                "schedule": sched + ((", kept " + cfg["snapshots.expiry"]) if cfg.get("snapshots.expiry") else ""),
                "enabled": True, "last_start": last, "last_end": None, "next_run": None,
                "result": "success" if last else "never", "exit_code": None, "can_run": False, "count": len(snaps),
            })
            jobs[-1]["next_run"] = jobs[-1].pop("next_run_calc")
    return jobs


def _iso_epoch(v):
    if not v:
        return None
    try:
        v = re.sub(r"\.\d+", "", v).replace("Z", "+00:00")
        m = re.match(r"(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)([+-]\d\d):?(\d\d)", v)
        if not m:
            return None
        t = calendar.timegm(time.strptime(m.group(1), "%Y-%m-%dT%H:%M:%S"))
        off = int(m.group(2)) * 3600 + (1 if m.group(2)[0] == "+" else -1) * int(m.group(3)) * 60
        return int(t - off) if t > 86400 else None
    except ValueError:
        return None


# ---- schedules in plain words, and the next time a cron line fires
DOW = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"]
DOW_ABBR = {"sun": 0, "mon": 1, "tue": 2, "wed": 3, "thu": 4, "fri": 5, "sat": 6}
MONTHS = ["", "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"]
CRON_AT = {"@hourly": "0 * * * *", "@daily": "0 0 * * *", "@midnight": "0 0 * * *", "@weekly": "0 0 * * 0",
           "@monthly": "0 0 1 * *", "@yearly": "0 0 1 1 *", "@annually": "0 0 1 1 *"}


def _cron_field(f, lo, hi, names=None):
    """Set of values a cron field matches, or None if it can't be read."""
    out = set()
    for part in f.lower().split(","):
        step = 1
        if "/" in part:
            part, st = part.split("/", 1)
            if not st.isdigit() or int(st) == 0:
                return None
            step = int(st)
        if part in ("*", ""):
            a, b = lo, hi
        elif "-" in part:
            a, b = part.split("-", 1)
            a = names.get(a[:3], a) if names else a
            b = names.get(b[:3], b) if names else b
            try:
                a, b = int(a), int(b)
            except ValueError:
                return None
        else:
            v = names.get(part[:3], part) if names else part
            try:
                a = b = int(v)
            except ValueError:
                return None
            if step > 1:
                b = hi
        out.update(range(a, b + 1, step))
    if names is not None:
        out = {x % 7 for x in out}
    return out


def cron_next(expr, after=None, limit_days=400):
    """Next start time (epoch) of a 5-field cron line, in the server's local time."""
    expr = CRON_AT.get(expr.strip(), expr)
    f = expr.split()
    if len(f) != 5:
        return None
    mi, hr, dom, mon, dow = (_cron_field(f[0], 0, 59), _cron_field(f[1], 0, 23), _cron_field(f[2], 1, 31),
                             _cron_field(f[3], 1, 12), _cron_field(f[4], 0, 7, DOW_ABBR))
    if None in (mi, hr, dom, mon, dow):
        return None
    dom_any, dow_any = f[2] == "*", f[4] == "*"
    t = int((after or time.time()) // 60 * 60 + 60)
    end = t + limit_days * 86400
    while t < end:
        lt = time.localtime(t)
        day_ok = (lt.tm_mday in dom) if dow_any else ((lt.tm_wday + 1) % 7 in dow) if dom_any else \
            (lt.tm_mday in dom or (lt.tm_wday + 1) % 7 in dow)
        if lt.tm_mon not in mon or not day_ok:
            t = int(time.mktime((lt.tm_year, lt.tm_mon, lt.tm_mday, 0, 0, 0, 0, 0, -1))) + 86400
            continue
        if lt.tm_hour not in hr:
            t = int(time.mktime((lt.tm_year, lt.tm_mon, lt.tm_mday, lt.tm_hour, 0, 0, 0, 0, -1))) + 3600
            continue
        if lt.tm_min in mi:
            return t
        t += 60
    return None


def cron_prev(expr, before=None):
    """Most recent start time at or before now (searches back up to 35 days)."""
    now = int(before or time.time())
    lo = now - 35 * 86400
    t = cron_next(expr, lo - 60, limit_days=36)
    last = None
    while t is not None and t <= now:
        last = t
        t = cron_next(expr, t, limit_days=36)
    return last


def _hm(h, m):
    return "%02d:%02d" % (h, m)


def _join(words):
    return words[0] if len(words) == 1 else ", ".join(words[:-1]) + " and " + words[-1]


def cron_text(expr):
    expr = expr.strip()
    if expr in CRON_AT:
        return {"@hourly": "Every hour", "@daily": "Every day at 00:00", "@midnight": "Every day at 00:00",
                "@weekly": "Every Sunday at 00:00", "@monthly": "On the 1st of every month at 00:00",
                "@yearly": "Every year on 1 January", "@annually": "Every year on 1 January"}[expr]
    if expr == "@reboot":
        return "When the server starts"
    f = expr.split()
    if len(f) != 5:
        return expr
    m, h, dom, mon, dow = f
    if m.startswith("*/") and h == "*" and dom == mon == dow == "*":
        return "Every %s minutes" % m[2:]
    if m.isdigit() and h == "*" and dom == mon == dow == "*":
        return "Every hour at :%02d" % int(m)
    if m.isdigit() and h.startswith("*/") and dom == mon == dow == "*":
        return "Every %s hours at :%02d" % (h[2:], int(m))
    if not m.isdigit():
        return expr
    hours = _cron_field(h, 0, 23)
    if not hours:
        return expr
    times = _join([_hm(x, int(m)) for x in sorted(hours)]) if len(hours) <= 4 else "%d times a day" % len(hours)
    if dom == "*" and mon == "*" and dow == "*":
        return "Every day at " + times
    if dom == "*" and mon == "*":
        days = _cron_field(dow, 0, 7, DOW_ABBR)
        if not days:
            return expr
        if days == {1, 2, 3, 4, 5}:
            return "Weekdays at " + times
        if days == {0, 6}:
            return "Weekends at " + times
        return "Every " + _join([DOW[d] for d in sorted(days)]) + " at " + times
    if dow == "*" and mon == "*" and dom.isdigit():
        n = int(dom)
        suf = "th" if 10 <= n % 100 <= 20 else {1: "st", 2: "nd", 3: "rd"}.get(n % 10, "th")
        return "On the %d%s of every month at %s" % (n, suf, times)
    return expr


def calendar_text(spec):
    """systemd OnCalendar in words, for the common shapes."""
    sp = spec.strip()
    simple = {"minutely": "Every minute", "hourly": "Every hour", "daily": "Every day at 00:00", "weekly": "Every Monday at 00:00",
              "monthly": "On the 1st of every month at 00:00", "yearly": "Every year on 1 January", "annually": "Every year on 1 January",
              "quarterly": "Every 3 months", "semiannually": "Every 6 months"}
    if sp.lower() in simple:
        return simple[sp.lower()]
    ev = re.match(r"^\*-\*-\*\s+0?0/(\d+):0?0(?::00)?$", sp)
    if ev:
        return "Every %s hours" % int(ev.group(1))
    m = re.match(r"^(?:([A-Za-z,.]+)\s+)?(\*|\d{4})-(\*|\d{1,2})-(\*|\d{1,2})\s+(\*|[\d,]+):(\*|\d{1,2}|\*/\d+|\d+/\d+)(?::\d{1,2})?$", sp)
    if not m:
        return sp
    days, y, mo, d, h, mi = m.groups()
    if h == "*":
        return "Every hour at :%02d" % int(mi) if mi.isdigit() else sp
    if not mi.isdigit():
        return sp
    times = _join([_hm(int(x), int(mi)) for x in h.split(",")])
    if days:
        names = {"mon": "Monday", "tue": "Tuesday", "wed": "Wednesday", "thu": "Thursday", "fri": "Friday", "sat": "Saturday", "sun": "Sunday"}
        ds = days.lower()
        if ds in ("mon..fri", "mon-fri"):
            return "Weekdays at " + times
        if ds in ("sat,sun", "sat..sun"):
            return "Weekends at " + times
        parts = [names.get(x[:3], x) for x in ds.split(",")]
        return "Every " + _join(parts) + " at " + times
    if mo == "*" and d == "*":
        return "Every day at " + times
    if mo == "*" and d.isdigit():
        n = int(d)
        suf = "th" if 10 <= n % 100 <= 20 else {1: "st", 2: "nd", 3: "rd"}.get(n % 10, "th")
        return "On the %d%s of every month at %s" % (n, suf, times)
    return sp


# ---- runs of a systemd unit, from the journal
J_START = "7d4958e842da4a758f6c1cdc7b36dcc5"     # Starting ...
J_DONE = "39f53479d3a045ac8e11786248231fbf"      # Finished ... / Started ...
J_DEACT = "7ad2d189f7e94e70a38c781354912448"     # Deactivated successfully
J_FAILED = "d9b373ed55a64feb8242e02dbe79a49c"    # Failed with result ...
J_JOBFAIL = "be02cf6855d2428ba40df7e9d022f03d"


def unit_runs(unit, days=30, keep=30):
    """Recent runs of a unit: start, end, ok, plus the last run's own output lines."""
    out, _ = run_json(["journalctl", "-u", unit, "--since", "-%ddays" % days, "-o", "json", "--no-pager", "-q",
                       "--output-fields=MESSAGE,MESSAGE_ID,JOB_RESULT,SYSLOG_IDENTIFIER,_PID"], timeout=30)
    runs, cur, lines = [], None, []
    for raw in (out or "").splitlines():
        try:
            e = json.loads(raw)
        except ValueError:
            continue
        ts = int(e.get("__REALTIME_TIMESTAMP", "0")) / 1e6
        mid = e.get("MESSAGE_ID")
        if mid == J_START:
            if cur:
                runs.append(cur)
            cur = {"start": int(ts), "end": None, "ok": None}
            lines = []
        elif cur is None:
            continue
        elif mid in (J_DONE, J_DEACT):
            if e.get("JOB_RESULT", "done") not in ("done", ""):
                cur["ok"] = False
            elif cur["ok"] is None:
                cur["ok"] = True
            cur["end"] = int(ts)
        elif mid in (J_FAILED, J_JOBFAIL):
            cur["ok"] = False
            cur["end"] = int(ts)
        elif e.get("SYSLOG_IDENTIFIER") != "systemd" and mid is None:
            msg = e.get("MESSAGE")
            if isinstance(msg, list):   # non-UTF8 output comes as bytes
                try:
                    msg = bytes(msg).decode("utf-8", "replace")
                except (TypeError, ValueError):
                    msg = None
            if isinstance(msg, str) and msg.strip():
                lines.append(msg.rstrip()[:300])
                lines = lines[-12:]
    if cur:
        runs.append(cur)
    return runs[-keep:], lines


# ---- where a backup writes to, and how big that is
PATH_RE = re.compile(r"(?<![\w.$-])(/(?:mnt|media|srv|backup|backups|data|storage|var/backups|home|opt|tank|pool)[\w@%+=:,./-]*)")


def _script_text(cmd):
    """The text of the script a job runs, when it is a readable text file (<64 KB)."""
    for tok in (cmd or "").split():
        tok = tok.strip("'\";")
        if tok.startswith("/") and os.path.isfile(tok):
            try:
                if os.path.getsize(tok) < 65536:
                    with open(tok, "rb") as fh:
                        data = fh.read()
                    if b"\0" not in data[:4096]:
                        return data.decode("utf-8", "replace")
            except OSError:
                pass
    return ""


def _du(path, timeout=20):
    out, err = run_json(["du", "-sxb", path], timeout=timeout, any_exit=True)
    try:
        return int((out or "").split()[0]), bool(err)
    except (ValueError, IndexError):
        return None, True


def backup_targets(*texts):
    """Folders a job seems to write to. The first text that names an existing
    folder wins (callers pass the description first, so "Nightly backup to
    /mnt/x" decides). Within a text, folders with "backup" in the path come
    first; otherwise the last path on an rsync/cp/tar line (its destination)."""
    def folders(text):
        out = []
        for m in PATH_RE.finditer(text or ""):
            p = m.group(1).rstrip("/.,;:")
            for cand in (p, os.path.dirname(p)):
                if cand and os.path.isdir(cand) and cand not in ("/mnt", "/media", "/srv", "/home", "/opt", "/data"):
                    if cand not in out:
                        out.append(cand)
                    break
        return out

    for text in texts:
        found = folders(text)
        if not found and text is texts[0]:
            named = [m.group(1).rstrip("/.,;:") for m in PATH_RE.finditer(text or "")]
            if named:
                return named[:1]                    # named in the description but not visible to us (root-only)
        if not found:
            continue
        named = [f for f in found if re.search(r"backup|bak|snapshot|archive|dump", f, re.I)]
        if named:
            named.sort(key=len, reverse=True)       # the most specific one
            keep = []
            for f in named:
                if not any(k.startswith(f.rstrip("/") + "/") for k in keep):
                    keep.append(f)
            return keep[:2]
        dests = []
        for line in (text or "").splitlines():
            if re.search(r"\b(rsync|cp|tar|rclone|restic|borg|mv|scp|zfs\s+send)\b", line):
                fl = folders(line)
                if fl:
                    dests.append(fl[-1])
        if dests:
            return list(dict.fromkeys(dests))[:2]
        if text is texts[0]:
            return found[:1]                        # the description named a folder: trust it
    return []


def target_info(path):
    info = {"path": path, "readable": os.access(path, os.R_OK | os.X_OK)}
    probe = path
    while probe and probe != "/" and not os.path.exists(probe):
        probe = os.path.dirname(probe)
    try:
        st = os.statvfs(probe or "/")
        info["disk_total"] = st.f_blocks * st.f_frsize
        info["disk_free"] = st.f_bavail * st.f_frsize
    except OSError:
        pass
    size, partial = _du(path)
    info["size"] = size
    info["size_partial"] = partial
    try:
        kids = [os.path.join(path, k) for k in os.listdir(path)]
    except OSError:
        kids = []
    dated = []
    for k in kids:
        if re.search(r"(19|20)\d\d[-_.]?\d\d[-_.]?\d\d", os.path.basename(k)):
            try:
                dated.append((os.path.getmtime(k), os.path.basename(k)))
            except OSError:
                pass
    if len(dated) >= 2:
        dated.sort()
        info["copies"] = len(dated)
        info["oldest"] = {"name": dated[0][1], "time": int(dated[0][0])}
        info["newest"] = {"name": dated[-1][1], "time": int(dated[-1][0])}
    try:
        info["modified"] = int(os.path.getmtime(path))
    except OSError:
        pass
    return info


def backups_report():
    jobs, errors = [], []
    for fn in (_timer_jobs, _cron_jobs, _snapshot_schedules):
        try:
            jobs += fn()
        except Exception as e:  # one broken source must not hide the others
            errors.append("%s: %s" % (fn.__name__.strip("_"), e))
    tools = [t for t in BACKUP_TOOLS if find_exe(t)]
    if os.path.exists("/opt/duplicati") or find_exe("duplicati-server"):
        tools.append("duplicati")
    return {"jobs": jobs, "tools": tools, "errors": errors,
            "root_crontab_hidden": not os.access("/var/spool/cron/crontabs", os.R_OK), "now": int(time.time())}


EXPORT_RE = re.compile(r"\b(?:incus|lxc)\s+export\s+(?:--?\S+\s+)*([A-Za-z0-9][A-Za-z0-9-]*)")


def backup_sets():
    """Where the server's backup jobs (systemd timers and cron) keep their copies, for the
    Storage card: one row per target folder, with its size and newest copy."""
    jobs = []
    for fn in (_timer_jobs, _cron_jobs):
        try:
            jobs += fn()
        except Exception:
            pass
    sets, seen = [], set()
    for j in jobs:
        m = EXPORT_RE.search((j.get("command") or "") + " " + (j.get("description") or ""))
        for t in j.get("targets") or []:
            path = t.get("path")
            if not path or path in seen:
                continue
            seen.add(path)
            newest = (t.get("newest") or {}).get("time") or j.get("last_end") or j.get("last_start") or t.get("modified")
            sets.append({
                "name": j.get("name") or path, "path": path, "tool": j.get("tool") or "",
                "size_bytes": t.get("size"), "size_partial": bool(t.get("size_partial")),
                "readable": t.get("readable"), "copies": t.get("copies"),
                "newest": newest, "result": j.get("result"),
                "instance": m.group(1) if m else None,
            })
    return sets


class BackupWatcher:
    """Backup targets for the Storage card, measured in the background every 15 minutes
    (du over a big backup folder can take a while)."""

    def __init__(self, period=900.0):
        self.period = period
        self.sets = None
        self.lock = threading.Lock()

    def start(self):
        t = threading.Thread(target=self.loop, name="backup-sets")
        t.daemon = True
        t.start()
        return self

    def loop(self):
        time.sleep(3.0)   # let the first readings out first
        while True:
            try:
                sets = backup_sets()
            except Exception:
                sets = []
            with self.lock:
                self.sets = sets
            time.sleep(self.period)

    def snapshot(self):
        with self.lock:
            return None if self.sets is None else [dict(x) for x in self.sets]


def attach_backup_sets(sets, disks):
    """Give each backup set the mount of the filesystem it is on (longest matching mount)."""
    for b in sets:
        best = None
        for d in disks:
            mnt = d["mount"]
            if b["path"] == mnt or b["path"].startswith(mnt.rstrip("/") + "/"):
                if best is None or len(mnt) > len(best):
                    best = mnt
        b["mount"] = best
    return sets


def instance_action(action, name, source="incus", arg=None):
    """Start, stop, restart or snapshot one instance. Runs as the normal user:
    the incus-admin / docker group already allows it, no sudo needed."""
    if action not in INSTANCE_ACTIONS:
        return {"ok": False, "message": "unknown action %r" % action}
    if not NAME_RE.match(name or ""):
        return {"ok": False, "message": "bad instance name"}
    if source in ("docker", "podman"):
        exe = find_exe(source)
        if not exe or action not in ("start", "stop", "restart", "force-stop", "delete"):
            return {"ok": False, "message": "%s can't %s from here" % (source, action)}
        cmd = [exe, {"force-stop": "kill", "delete": "rm"}.get(action, action), name]
    else:
        exe = lxd_cli() if source == "lxd" else find_exe("incus")
        if not exe:
            return {"ok": False, "message": "%s is not installed" % source}
        proj, _, inst = name.rpartition("/")
        pa = ["--project", proj] if proj else []
        if action == "set-limits":
            return set_limits(exe, inst, pa, name, arg)
        if action == "snap-schedule":
            return set_snap_schedule(exe, inst, pa, name, arg)
        if action in ("rename-snapshot", "keep-snapshot"):
            return rename_keep_snapshot(exe, source, inst, proj, name, action, arg)
        if action == "start":
            cmd = [exe, "start", inst] + pa
        elif action == "delete":
            cmd = [exe, "delete", inst] + pa
        elif action == "rename":
            if not arg or not re.match(r"^[A-Za-z][A-Za-z0-9-]{0,62}$", arg):
                return {"ok": False, "message": "the new name may use letters, digits and dashes, and must start with a letter"}
            cmd = [exe, "rename", inst, arg] + pa
        elif action == "stop":
            cmd = [exe, "stop", inst, "--timeout", "60"] + pa
        elif action == "force-stop":
            cmd = [exe, "stop", inst, "--force"] + pa
        elif action == "restart":
            cmd = [exe, "restart", inst, "--timeout", "60"] + pa
        elif action == "snapshot":
            snap = arg or time.strftime("snap-%Y%m%d-%H%M%S")
            if not NAME_RE.match(snap) or "/" in snap:
                return {"ok": False, "message": "bad snapshot name"}
            # --no-expiry: a snapshot taken by hand stays until it is deleted by hand, even when the
            # instance has snapshots.expiry for its automatic ones (Incus would otherwise expire it too).
            cmd = ([exe, "snapshot", inst, snap] if source == "lxd" else [exe, "snapshot", "create", inst, snap]) + pa + ["--no-expiry"]
        else:  # delete-snapshot / restore-snapshot
            if not arg or not NAME_RE.match(arg) or "/" in arg:
                return {"ok": False, "message": "bad snapshot name"}
            if source == "lxd":
                cmd = ([exe, "restore", inst, arg] if action == "restore-snapshot" else [exe, "delete", "%s/%s" % (inst, arg)]) + pa
            else:
                cmd = [exe, "snapshot", "delete" if action == "delete-snapshot" else "restore", inst, arg] + pa
    wait = 600 if action == "restore-snapshot" else 150
    out, err = run_json(cmd, timeout=wait)
    if err and action == "snapshot" and "no-expiry" in err:
        # Very old client without --no-expiry: take it anyway.
        cmd = cmd[:-1]
        out, err = run_json(cmd, timeout=wait)
    if err and action in ("snapshot", "delete-snapshot", "restore-snapshot") and "unknown command" in err.lower():
        # Older incus: "incus snapshot NAME SNAP" / "incus delete NAME/SNAP" / "incus restore NAME SNAP"
        cmd = ([exe, "snapshot", inst, snap] if action == "snapshot" else
               [exe, "restore", inst, arg] if action == "restore-snapshot" else
               [exe, "delete", "%s/%s" % (inst, arg)]) + pa
        out, err = run_json(cmd, timeout=wait)
    if err:
        hint = " (try Force stop)" if action in ("stop", "restart") and "timeout" in err.lower() else ""
        return {"ok": False, "message": err + hint}
    done = {"start": "started", "stop": "stopped", "force-stop": "stopped", "restart": "restarted",
            "snapshot": "snapshot %s taken" % (snap if action == "snapshot" else ""), "delete-snapshot": "snapshot %s deleted" % arg,
            "restore-snapshot": "restored to snapshot %s" % arg, "delete": "deleted",
            "rename": "renamed to %s" % arg}[action]
    return {"ok": True, "message": "%s %s" % (name, done)}


def _snap_keep(exe, inst, proj, snap):
    """Clear a snapshot's expiry date, so Incus/LXD never deletes it on its own (the REST call
    behind it: PUT /1.0/instances/INST/snapshots/SNAP with a zero expires_at)."""
    url = "/1.0/instances/%s/snapshots/%s" % (inst, snap) + ("?project=" + proj if proj else "")
    _, err = run_json([exe, "query", "-X", "PUT", "--wait", url, "--data", '{"expires_at": "0001-01-01T00:00:00Z"}'], timeout=60)
    return err


def rename_keep_snapshot(exe, source, inst, proj, name, action, arg):
    """rename-snapshot OLD:NEW[:keep] renames a snapshot (and with keep also clears its expiry);
    keep-snapshot SNAP only clears the expiry. Renaming alone never changes when Incus deletes it."""
    parts = (arg or "").split(":")
    if action == "keep-snapshot":
        parts = [parts[0], "", "keep"]
    if len(parts) < 2 or any(not NAME_RE.match(x) or "/" in x for x in parts[:2] if x or action == "rename-snapshot"):
        return {"ok": False, "message": "bad snapshot name (letters, digits, dot, dash and underscore; up to 63)"}
    old, new, keep = parts[0], parts[1], len(parts) > 2 and parts[2] == "keep"
    pa = ["--project", proj] if proj else []
    if new and new != old:
        if source == "lxd":
            cmd = [exe, "rename", "%s/%s" % (inst, old), "%s/%s" % (inst, new)] + pa
        else:
            cmd = [exe, "snapshot", "rename", inst, old, new] + pa
        _, err = run_json(cmd, timeout=120)
        if err and "unknown command" in err.lower():
            _, err = run_json([exe, "rename", "%s/%s" % (inst, old), "%s/%s" % (inst, new)] + pa, timeout=120)
        if err:
            return {"ok": False, "message": err}
    target = new or old
    if keep:
        err = _snap_keep(exe, inst, proj, target)
        if err:
            return {"ok": False, "message": ("renamed to %s, but " % target if new and new != old else "") + "couldn't keep it: " + err}
    if new and new != old:
        return {"ok": True, "message": "%s: snapshot %s renamed to %s%s" % (name, old, new, ", kept until you delete it" if keep else "")}
    return {"ok": True, "message": "%s: snapshot %s is kept until you delete it" % (name, target)}


SNAP_DAYS = {"mon": 1, "tue": 2, "wed": 3, "thu": 4, "fri": 5, "sat": 6, "sun": 0}


def set_snap_schedule(exe, inst, pa, name, arg):
    """arg: schedule=off|hourly|every-6h|daily-03:00|weekly-sun-03:00,keep=7d|never,stopped=0|1"""
    opts = dict(p.split("=", 1) for p in (arg or "").split(",") if "=" in p)
    sch = opts.get("schedule", "")
    m_daily = re.match(r"^daily-([01]?\d|2[0-3]):([0-5]\d)$", sch)
    m_week = re.match(r"^weekly-(mon|tue|wed|thu|fri|sat|sun)-([01]?\d|2[0-3]):([0-5]\d)$", sch)
    m_every = re.match(r"^every-(2|3|4|6|8|12)h$", sch)
    if sch == "off":
        cron = ""
    elif sch == "hourly":
        cron = "0 * * * *"
    elif m_every:
        cron = "0 */%s * * *" % m_every.group(1)
    elif m_daily:
        cron = "%d %d * * *" % (int(m_daily.group(2)), int(m_daily.group(1)))
    elif m_week:
        cron = "%d %d * * %d" % (int(m_week.group(3)), int(m_week.group(2)), SNAP_DAYS[m_week.group(1)])
    else:
        return {"ok": False, "message": "schedule not understood"}
    keep = opts.get("keep", "never")
    if keep != "never" and not re.match(r"^(1|2|3|7|14|30|60|90|365)d$", keep):
        return {"ok": False, "message": "keep not understood"}
    stopped = opts.get("stopped", "0") == "1"
    steps = []
    if cron:
        steps.append([exe, "config", "set", inst, "snapshots.schedule=" + cron] + pa)
        steps.append([exe, "config", "set", inst, "snapshots.schedule.stopped=" + ("true" if stopped else "false")] + pa)
        steps.append(([exe, "config", "set", inst, "snapshots.expiry=" + keep] if keep != "never"
                      else [exe, "config", "unset", inst, "snapshots.expiry"]) + pa)
    else:
        for k in ("snapshots.schedule", "snapshots.schedule.stopped", "snapshots.expiry"):
            steps.append([exe, "config", "unset", inst, k] + pa)
    for cmd in steps:
        out, err = run_json(cmd, timeout=60)
        if err and "unset" not in cmd and "not found" not in err.lower():
            return {"ok": False, "message": err}
    if not cron:
        return {"ok": True, "message": "%s: automatic snapshots turned off" % name}
    return {"ok": True, "message": "%s: automatic snapshots %s, kept %s%s" % (name, cron_text(cron), keep if keep != "never" else "forever",
                                                                    ", also while stopped" if stopped else "")}


def set_limits(exe, inst, pa, name, arg):
    """arg like "cpu=4,memory=8,disk=40" (GiB; 0 = no limit for cpu/memory). Disk can only grow."""
    if not arg or not LIMITS_RE.match(arg):
        return {"ok": False, "message": "bad limits (like cpu=4,memory=8,disk=40)"}
    vals = dict(kv.split("=") for kv in arg.split(",") if kv)
    done, notes = [], []
    if "cpu" in vals:
        v = int(vals["cpu"])
        cmd = [exe, "config", "set", inst, "limits.cpu=%d" % v] if v else [exe, "config", "unset", inst, "limits.cpu"]
        out, err = run_json(cmd + pa, timeout=60)
        if err:
            return {"ok": False, "message": err}
        done.append("CPU %s" % (v or "no limit"))
    if "memory" in vals:
        v = int(vals["memory"])
        cmd = [exe, "config", "set", inst, "limits.memory=%dGiB" % v] if v else [exe, "config", "unset", inst, "limits.memory"]
        out, err = run_json(cmd + pa, timeout=60)
        if err:
            return {"ok": False, "message": err}
        done.append("memory %s" % ("%d GiB" % v if v else "no limit"))
    if "disk" in vals and int(vals["disk"]) > 0:
        v = int(vals["disk"])
        out, err = run_json([exe, "config", "device", "set", inst, "root", "size=%dGiB" % v] + pa, timeout=300)
        if err and ("doesn't exist" in err or "not found" in err.lower() or "profile" in err.lower()):
            out, err = run_json([exe, "config", "device", "override", inst, "root", "size=%dGiB" % v] + pa, timeout=300)
        if err:
            return {"ok": False, "message": "disk: " + err + (" (disks can only grow, not shrink)" if "shrink" in err.lower() else "")}
        done.append("disk %d GiB" % v)
    out, _ = run_json([exe, "list", inst, "--format", "json"] + pa, timeout=30)
    try:
        info = (json.loads(out or "[]") or [{}])[0]
        if info.get("type") == "virtual-machine" and (info.get("status") or "").lower() == "running":
            notes.append("a VM picks up memory and disk changes after a restart")
    except (ValueError, IndexError, AttributeError):
        pass
    return {"ok": True, "message": "%s: %s%s" % (name, ", ".join(done) or "nothing changed", ("; " + "; ".join(notes)) if notes else "")}


# ---------------------------------------------------------------- instance settings
# The Settings window for one container or VM: start with the server, boot order,
# CPU / memory / disk limits, network adapters, extra drives, VM firmware and
# passthrough, and delete protection. --instance-config reads it all (plus the
# choices: networks, pools, volumes, host USB and PCI devices); --instance-apply
# takes the wanted settings as JSON on stdin and writes them in one go (incus
# query PUT, the same thing "incus config edit" does), so either everything
# changes or nothing does. Runs as the normal user, like the other instance
# controls: the incus-admin group allows it.

SET_SIZE_RE = re.compile(r"^\d{1,7}(\.\d{1,3})?(B|kB|MB|GB|TB|KiB|MiB|GiB|TiB)$")
SET_DISK_RATE_RE = re.compile(r"^\d{1,7}(\.\d{1,3})?(kB|MB|GB|KiB|MiB|GiB|iops)$")
SET_NET_RATE_RE = re.compile(r"^\d{1,7}(\.\d{1,3})?(bit|kbit|Mbit|Gbit)$")
SET_CPU_RE = re.compile(r"^(\d{1,3}|\d{1,3}(-\d{1,3})?(,\d{1,3}(-\d{1,3})?)*)$")
SET_DEV_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$")
SET_MAC_RE = re.compile(r"^([0-9a-f]{2}:){5}[0-9a-f]{2}$")
SET_IPV4_RE = re.compile(r"^(25[0-5]|2[0-4]\d|1?\d?\d)(\.(25[0-5]|2[0-4]\d|1?\d?\d)){3}$")
SET_HEX4_RE = re.compile(r"^[0-9a-f]{4}$")
SET_PCI_RE = re.compile(r"^[0-9a-f]{4}:[0-9a-f]{2}:[0-9a-f]{2}\.[0-7]$")
SET_PATH_RE = re.compile(r"^/[^\0\n\r]{0,1000}$")
SET_IFACE_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._@-]{0,14}$")
# Disks Incus adds for itself (the agent and cloud-init drives): kept, not shown.
SET_SYSTEM_DISK_SOURCES = ("agent:config", "cloud-init:config")


def _inst_url(inst, proj, extra=""):
    q = "?project=" + proj if proj else ""
    return "/1.0/instances/%s%s%s" % (inst, extra, q)


def _incus_get(exe, url, timeout=30):
    out, err = run_json([exe, "query", url], timeout=timeout)
    if err:
        return None, err
    try:
        return json.loads(out or "null"), None
    except ValueError as e:
        return None, "bad answer from %s (%s)" % (os.path.basename(exe), e)


def _settings_exe(source):
    if source not in ("incus", "lxd"):
        return None, "%s instances have no settings here" % source
    exe = lxd_cli() if source == "lxd" else find_exe("incus")
    if not exe:
        return None, "%s is not installed" % source
    return exe, None


def _bool(v, default=None):
    if v is None or v == "":
        return default
    return str(v).lower() in ("true", "1", "yes", "on")


def _int_or_none(v):
    try:
        return int(v) if v not in (None, "") else None
    except (TypeError, ValueError):
        return None


def _nic_view(name, dev, local, cfg):
    """One network adapter as the app shows it."""
    nictype = dev.get("nictype") or ""
    if dev.get("network"):
        kind, target = "network", dev["network"]
    elif nictype == "bridged":
        kind, target = "bridge", dev.get("parent") or ""
    elif nictype == "macvlan":
        kind, target = "macvlan", dev.get("parent") or ""
    else:
        kind, target = "other", nictype or "?"
    return {"name": name, "kind": kind, "target": target,
            "ipv4": dev.get("ipv4.address") or "", "hwaddr": dev.get("hwaddr") or "",
            "mac_now": cfg.get("volatile.%s.hwaddr" % name) or "",
            "ingress": dev.get("limits.ingress") or "", "egress": dev.get("limits.egress") or "",
            "from_profile": name not in local}


def instance_settings(name, source="incus"):
    """Everything the Settings window shows for one instance, plus the choices it offers."""
    if not NAME_RE.match(name or ""):
        return {"ok": False, "message": "bad instance name"}
    exe, err = _settings_exe(source)
    if err:
        return {"ok": False, "message": err}
    proj, _, inst = name.rpartition("/")
    info, err = _incus_get(exe, _inst_url(inst, proj))
    if err or not isinstance(info, dict):
        return {"ok": False, "message": err or "no such instance"}
    return {"ok": True, "name": name, "source": source, "type": "vm" if info.get("type") == "virtual-machine" else "container",
            "status": (info.get("status") or "").lower(), "profiles": info.get("profiles") or [],
            "settings": _read_settings(info), "choices": settings_choices(exe, proj)}


def _read_settings(info):
    """The instance's settings in the app's terms (from its expanded config and devices)."""
    cfg = info.get("expanded_config") or {}
    local_cfg = info.get("config") or {}
    devs = info.get("expanded_devices") or {}
    local = info.get("devices") or {}
    auto = cfg.get("boot.autostart")
    s = {
        "autostart": "always" if _bool(auto) else ("never" if auto not in (None, "", "last-state") else "last"),
        "autostart_priority": _int_or_none(cfg.get("boot.autostart.priority")),
        "autostart_delay": _int_or_none(cfg.get("boot.autostart.delay")),
        "stop_priority": _int_or_none(cfg.get("boot.stop.priority")),
        "shutdown_timeout": _int_or_none(cfg.get("boot.host_shutdown_timeout")),
        "cpu": cfg.get("limits.cpu") or "",
        "memory": cfg.get("limits.memory") or "",
        "cpu_allowance": cfg.get("limits.cpu.allowance") or "",
        "cpu_priority": _int_or_none(cfg.get("limits.cpu.priority")),
        "memory_swap": _bool(cfg.get("limits.memory.swap"), True),
        "memory_enforce": cfg.get("limits.memory.enforce") or "hard",
        "processes": _int_or_none(cfg.get("limits.processes")),
        "secureboot": _bool(cfg.get("security.secureboot"), True),
        "protect_delete": _bool(cfg.get("security.protection.delete"), False),
        "root": {}, "nics": [], "disks": [], "usb": [], "pci": [], "tpm": False, "other_devices": [],
    }
    # Where a setting comes from a profile instead of the instance itself (shown as a hint).
    s["from_profile"] = sorted(k for k in ("boot.autostart", "limits.cpu", "limits.memory", "security.secureboot",
                                           "security.protection.delete") if k in cfg and k not in local_cfg)
    for dn in sorted(devs):
        d = devs[dn]
        if not isinstance(d, dict):
            continue
        t = d.get("type")
        if t == "disk" and d.get("path") == "/" and not s["root"]:
            s["root"] = {"name": dn, "pool": d.get("pool") or "", "size": d.get("size") or "",
                         "read": d.get("limits.read") or "", "write": d.get("limits.write") or "",
                         "from_profile": dn not in local}
        elif t == "disk" and (d.get("source") in SET_SYSTEM_DISK_SOURCES):
            continue
        elif t == "disk":
            kind = "volume" if d.get("pool") else "path"
            s["disks"].append({"name": dn, "kind": kind, "pool": d.get("pool") or "", "source": d.get("source") or "",
                               "path": d.get("path") or "", "readonly": _bool(d.get("readonly"), False),
                               "from_profile": dn not in local})
        elif t == "nic":
            s["nics"].append(_nic_view(dn, d, local, cfg))
        elif t == "usb":
            s["usb"].append({"name": dn, "vendorid": d.get("vendorid") or "", "productid": d.get("productid") or "",
                             "from_profile": dn not in local})
        elif t in ("pci", "gpu"):
            s["pci"].append({"name": dn, "kind": t, "address": d.get("address") or d.get("pci") or "",
                             "from_profile": dn not in local})
        elif t == "tpm":
            s["tpm"] = True
        elif t != "none":
            s["other_devices"].append({"name": dn, "type": t})
    return s


def settings_choices(exe, proj):
    """Networks, pools and their custom volumes, and the host's USB, GPU and PCI devices."""
    pa = ["--project", proj] if proj else []
    ch = {"networks": [], "pools": [], "volumes": [], "usb": [], "pci": [], "host_nics": []}
    out, err = run_json([exe, "network", "list", "--format", "json"] + pa, timeout=20)
    try:
        for n in json.loads(out or "[]") if not err else []:
            c = n.get("config") or {}
            ch["networks"].append({"name": n.get("name"), "type": n.get("type"), "managed": bool(n.get("managed")),
                                   "ipv4": c.get("ipv4.address") or "", "used_by": len(n.get("used_by") or [])})
    except (ValueError, AttributeError):
        pass
    out, err = run_json([exe, "storage", "list", "--format", "json"], timeout=20)
    try:
        pools = [p.get("name") for p in json.loads(out or "[]")] if not err else []
    except (ValueError, AttributeError):
        pools = []
    ch["pools"] = pools
    for p in pools:
        out, err = run_json([exe, "storage", "volume", "list", p, "--format", "json"] + pa, timeout=20)
        try:
            for v in json.loads(out or "[]") if not err else []:
                if v.get("type") == "custom":
                    ch["volumes"].append({"pool": p, "name": v.get("name"), "size": (v.get("config") or {}).get("size") or "",
                                          "content": v.get("content_type") or "filesystem", "used_by": v.get("used_by") or []})
        except (ValueError, AttributeError):
            pass
    res, err = _incus_get(exe, "/1.0/resources", timeout=30)
    if isinstance(res, dict):
        gpu_addrs = set()
        for g in ((res.get("gpu") or {}).get("cards") or []):
            a = g.get("pci_address") or ""
            gpu_addrs.add(a)
            ch["pci"].append({"address": a, "kind": "gpu", "name": "%s %s" % (g.get("vendor") or "", g.get("product") or "GPU"),
                              "driver": g.get("driver") or ""})
        for d in ((res.get("pci") or {}).get("devices") or []):
            a = d.get("pci_address") or ""
            if a in gpu_addrs:
                continue
            ch["pci"].append({"address": a, "kind": "pci", "name": "%s %s" % (d.get("vendor") or "", d.get("product") or "device"),
                              "driver": d.get("driver") or "", "iommu_group": d.get("iommu_group")})
        for d in ((res.get("usb") or {}).get("devices") or []):
            if (d.get("vendor_id") or "") in ("1d6b",):   # Linux root hubs
                continue
            ch["usb"].append({"vendorid": d.get("vendor_id") or "", "productid": d.get("product_id") or "",
                              "name": ("%s %s" % (d.get("vendor") or "", d.get("product") or "")).strip() or "USB device"})
        for c in ((res.get("network") or {}).get("cards") or []):
            for port in c.get("ports") or []:
                if port.get("id"):
                    ch["host_nics"].append({"name": port["id"], "link": bool(port.get("link_detected")),
                                            "card": ("%s %s" % (c.get("vendor") or "", c.get("product") or "")).strip()})
    return ch


def _check_settings(w, vm):
    """Validate the wanted settings from the app. Returns an error message or None."""
    if not isinstance(w, dict):
        return "bad settings"
    if w.get("autostart") not in (None, "always", "never", "last"):
        return "autostart must be always, never or last"
    for k, lo, hi in (("autostart_priority", -1000, 1000), ("autostart_delay", 0, 3600), ("stop_priority", -1000, 1000),
                      ("shutdown_timeout", 1, 3600), ("cpu_priority", 0, 10), ("processes", 1, 10000000)):
        v = w.get(k)
        if v is not None and (not isinstance(v, int) or isinstance(v, bool) or not lo <= v <= hi):
            return "%s must be a whole number from %d to %d" % (k.replace("_", " "), lo, hi)
    if w.get("cpu") and not SET_CPU_RE.match(str(w["cpu"])):
        return "CPU must be a number of cores (like 4) or the cores to use (like 0-3)"
    mem = w.get("memory")
    if mem and not (SET_SIZE_RE.match(str(mem)) or re.match(r"^([1-9]\d?|100)%$", str(mem))):
        return "memory must be a size like 8GiB or a share like 50%"
    if w.get("cpu_allowance") and not re.match(r"^(\d{1,3}%|\d{1,4}ms/\d{1,4}ms)$", str(w["cpu_allowance"])):
        return "CPU allowance must be like 50% or 25ms/100ms"
    if w.get("memory_enforce") not in (None, "hard", "soft"):
        return "memory enforce must be hard or soft"
    root = w.get("root") or {}
    if not isinstance(root, dict):
        return "bad root disk"
    if root.get("size") and not SET_SIZE_RE.match(str(root["size"])):
        return "root disk size must be like 40GiB"
    for k in ("read", "write"):
        if root.get(k) and not SET_DISK_RATE_RE.match(str(root[k])):
            return "disk %s limit must be like 100MB (per second) or 500iops" % k
    names = set()
    for nic in w.get("nics") or []:
        if not isinstance(nic, dict) or not SET_DEV_RE.match(str(nic.get("name") or "")):
            return "bad network adapter name"
        if nic["name"] in names:
            return "two devices are called %s" % nic["name"]
        names.add(nic["name"])
        if nic.get("kind") == "other":
            continue
        if nic.get("kind") not in ("network", "bridge", "macvlan"):
            return "%s: pick a network" % nic["name"]
        if not SET_IFACE_RE.match(str(nic.get("target") or "")):
            return "%s: bad network or host port name" % nic["name"]
        if nic.get("ipv4") and (nic.get("kind") != "network" or not SET_IPV4_RE.match(str(nic["ipv4"]))):
            return "%s: a fixed IPv4 address needs an Incus-managed network, written like 10.10.10.50" % nic["name"]
        if nic.get("hwaddr") and not SET_MAC_RE.match(str(nic["hwaddr"]).lower()):
            return "%s: MAC address must be like 00:16:3e:12:34:56" % nic["name"]
        for k in ("ingress", "egress"):
            if nic.get(k) and not SET_NET_RATE_RE.match(str(nic[k])):
                return "%s: speed limit must be like 100Mbit" % nic["name"]
    for d in w.get("disks") or []:
        if not isinstance(d, dict) or not SET_DEV_RE.match(str(d.get("name") or "")) or d["name"] == "root":
            return "bad drive name"
        if d["name"] in names:
            return "two devices are called %s" % d["name"]
        names.add(d["name"])
        if d.get("kind") not in ("volume", "path", "new-volume"):
            return "%s: bad drive kind" % d["name"]
        if d["kind"] != "path" and (not POOL_RE.match(str(d.get("pool") or "")) or not POOL_RE.match(str(d.get("source") or ""))):
            return "%s: pick a storage pool and volume" % d["name"]
        if d["kind"] == "new-volume" and not SET_SIZE_RE.match(str(d.get("size") or "")):
            return "%s: give the new volume a size like 100GiB" % d["name"]
        if d["kind"] == "path":
            src = str(d.get("source") or "")
            if not SET_PATH_RE.match(src) or "/../" in src + "/" or not os.path.exists(src):
                return "%s: the server folder %s doesn't exist" % (d["name"], src)
        p = str(d.get("path") or "")
        if not (vm and d["kind"] != "path" and p == "") and (not SET_PATH_RE.match(p) or p == "/" or "/../" in p + "/"):
            return "%s: where it shows up inside must be a folder like /mnt/data" % d["name"]
    for u in w.get("usb") or []:
        if not isinstance(u, dict) or not SET_DEV_RE.match(str(u.get("name") or "")) or u["name"] in names:
            return "bad USB device name"
        names.add(u["name"])
        if not SET_HEX4_RE.match(str(u.get("vendorid") or "")) or (u.get("productid") and not SET_HEX4_RE.match(str(u["productid"]))):
            return "%s: bad USB vendor or product id" % u["name"]
    for p in w.get("pci") or []:
        if not isinstance(p, dict) or not SET_DEV_RE.match(str(p.get("name") or "")) or p["name"] in names:
            return "bad PCI device name"
        names.add(p["name"])
        if p.get("kind") not in ("gpu", "pci") or not SET_PCI_RE.match(str(p.get("address") or "")):
            return "%s: bad PCI address" % p["name"]
        if p["kind"] == "pci" and not vm:
            return "%s: whole PCI devices can only be passed to VMs" % p["name"]
    return None


def _set_key(cfg, key, value):
    if value is None or value == "":
        cfg.pop(key, None)
    else:
        cfg[key] = str(value)


def _merge_device(local, expanded, name, base_type, keys, drop=()):
    """The device as it should be stored on the instance: its own copy if it has one, else the
    profile's copy (so the change only touches this instance), with keys set or removed."""
    d = dict(local.get(name) or expanded.get(name) or {"type": base_type})
    if d.get("type") != base_type:
        d = {"type": base_type}
    for k in drop:
        d.pop(k, None)
    for k, v in keys.items():
        _set_key(d, k, v)
    return d


def apply_instance_settings(name, source, wanted):
    """Write the Settings window's changes. Returns what changed and what needs a restart."""
    if not NAME_RE.match(name or ""):
        return {"ok": False, "message": "bad instance name"}
    exe, err = _settings_exe(source)
    if err:
        return {"ok": False, "message": err}
    proj, _, inst = name.rpartition("/")
    pa = ["--project", proj] if proj else []
    info, err = _incus_get(exe, _inst_url(inst, proj))
    if err or not isinstance(info, dict):
        return {"ok": False, "message": err or "no such instance"}
    vm = info.get("type") == "virtual-machine"
    running = (info.get("status") or "").lower() == "running"
    bad = _check_settings(wanted, vm)
    if bad:
        return {"ok": False, "message": bad}
    cur = _read_settings(info)
    cfg = dict(info.get("config") or {})
    expanded = info.get("expanded_devices") or {}
    local = info.get("devices") or {}
    devices = {k: dict(v) for k, v in local.items()}
    changed, notes = [], []

    w = wanted
    if "autostart" in w and w["autostart"] != cur.get("autostart"):
        if w["autostart"] == "last":
            cfg.pop("boot.autostart", None)
            if "boot.autostart" in (info.get("expanded_config") or {}) and "boot.autostart" not in (info.get("config") or {}):
                notes.append("a profile still sets start with the server; change it in the profile to follow last state")
        else:
            cfg["boot.autostart"] = "true" if w["autostart"] == "always" else "false"
        changed.append("start with the server: %s" % {"always": "always", "never": "never", "last": "if it was running"}[w["autostart"]])
    for label, key, k in (("start order", "boot.autostart.priority", "autostart_priority"), ("start delay", "boot.autostart.delay", "autostart_delay"),
                          ("stop order", "boot.stop.priority", "stop_priority"), ("shutdown wait", "boot.host_shutdown_timeout", "shutdown_timeout")):
        if k in w:
            v = w[k]
            if v != cur.get(k):
                _set_key(cfg, key, v)
                changed.append(label)
    if "cpu" in w and str(w["cpu"] or "") != str(cur.get("cpu") or ""):
        _set_key(cfg, "limits.cpu", w["cpu"])
        changed.append("CPU %s" % (w["cpu"] or "no limit"))
    if "memory" in w and str(w["memory"] or "") != str(cur.get("memory") or ""):
        _set_key(cfg, "limits.memory", w["memory"])
        changed.append("memory %s" % (w["memory"] or "no limit"))
    if not vm:
        if "cpu_allowance" in w and (w["cpu_allowance"] or "") != (cur.get("cpu_allowance") or ""):
            _set_key(cfg, "limits.cpu.allowance", w["cpu_allowance"])
            changed.append("CPU share %s" % (w["cpu_allowance"] or "no limit"))
        if "cpu_priority" in w and w["cpu_priority"] != cur.get("cpu_priority"):
            _set_key(cfg, "limits.cpu.priority", w["cpu_priority"])
            changed.append("CPU priority")
        if "memory_swap" in w and bool(w["memory_swap"]) != bool(cur.get("memory_swap")):
            if w["memory_swap"]:
                cfg.pop("limits.memory.swap", None)
            else:
                cfg["limits.memory.swap"] = "false"
            changed.append("swap %s" % ("on" if w["memory_swap"] else "off"))
        if "memory_enforce" in w and w["memory_enforce"] and w["memory_enforce"] != cur.get("memory_enforce"):
            if w["memory_enforce"] == "hard":
                cfg.pop("limits.memory.enforce", None)
            else:
                cfg["limits.memory.enforce"] = "soft"
            changed.append("memory limit %s" % w["memory_enforce"])
        if "processes" in w and w["processes"] != cur.get("processes"):
            _set_key(cfg, "limits.processes", w["processes"])
            changed.append("process limit")
    if vm and "secureboot" in w and bool(w["secureboot"]) != bool(cur.get("secureboot")):
        cfg["security.secureboot"] = "true" if w["secureboot"] else "false"
        changed.append("Secure Boot %s" % ("on" if w["secureboot"] else "off"))
        if running:
            notes.append("Secure Boot changes when %s next starts" % name)
    if "protect_delete" in w and bool(w["protect_delete"]) != bool(cur.get("protect_delete")):
        if w["protect_delete"]:
            cfg["security.protection.delete"] = "true"
        else:
            cfg.pop("security.protection.delete", None)
            if (info.get("expanded_config") or {}).get("security.protection.delete") == "true" and "security.protection.delete" not in (info.get("config") or {}):
                cfg["security.protection.delete"] = "false"
        changed.append("delete protection %s" % ("on" if w["protect_delete"] else "off"))

    # Root disk: size and speed limits.
    root_w, root_c = w.get("root") or {}, cur.get("root") or {}
    rname = root_c.get("name") or "root"
    rkeys = {}
    if root_w.get("size") and root_w["size"] != root_c.get("size"):
        old, new = parse_size(root_c.get("size")), parse_size(root_w["size"])
        if old and new and new < old:
            return {"ok": False, "message": "disks can only grow, not shrink (now %s)" % root_c.get("size")}
        rkeys["size"] = root_w["size"]
        changed.append("disk size %s" % root_w["size"])
    for k in ("read", "write"):
        if k in root_w and (root_w[k] or "") != (root_c.get(k) or ""):
            rkeys["limits." + k] = root_w[k] or None
            changed.append("disk %s limit %s" % (k, root_w[k] or "off"))
    if rkeys and root_c:
        devices[rname] = _merge_device(local, expanded, rname, "disk", rkeys)

    # Devices: network adapters, drives, USB, PCI/GPU, TPM. Anything removed that comes from a
    # profile is hidden on this instance with a "none" device of the same name.
    from_profiles = _profile_devices(exe, info)

    def remove(dn):
        if dn in from_profiles:
            devices[dn] = {"type": "none"}
        else:
            devices.pop(dn, None)

    def sync(kind, wanted_list, cur_list, build, label):
        if wanted_list is None:
            return
        cur_by = {x["name"]: x for x in cur_list}
        want_by = {x["name"]: x for x in wanted_list}
        for dn in cur_by:
            if dn not in want_by:
                remove(dn)
                changed.append("removed %s %s" % (label, dn))
        for dn, x in want_by.items():
            old = cur_by.get(dn)
            dev = build(x, old)
            if dev is None:
                continue
            if old is None or dev != _merge_device(local, expanded, dn, dev["type"], {}):
                devices[dn] = dev
                changed.append(("added %s %s" if old is None else "changed %s %s") % (label, dn))

    def build_nic(x, old):
        if x.get("kind") == "other":
            return None
        drop = ("network", "nictype", "parent")
        keys = {"ipv4.address": x.get("ipv4") or None, "hwaddr": (x.get("hwaddr") or "").lower() or None,
                "limits.ingress": x.get("ingress") or None, "limits.egress": x.get("egress") or None}
        if x["kind"] == "network":
            keys["network"] = x["target"]
        else:
            keys["nictype"] = "bridged" if x["kind"] == "bridge" else "macvlan"
            keys["parent"] = x["target"]
        if old and old.get("kind") == x["kind"] and old.get("target") == x["target"]:
            drop = ()
        dev = _merge_device(local, expanded, x["name"], "nic", keys, drop)
        if x["kind"] != "network":
            dev.pop("network", None)
        return dev

    def build_disk(x, old):
        if x["kind"] == "path":
            keys = {"source": x["source"], "path": x["path"], "readonly": "true" if x.get("readonly") else None, "pool": None}
        else:
            keys = {"pool": x["pool"], "source": x["source"], "path": x.get("path") or None, "readonly": "true" if x.get("readonly") else None}
        return _merge_device(local, expanded, x["name"], "disk", keys)

    def build_usb(x, old):
        return _merge_device(local, expanded, x["name"], "usb", {"vendorid": x["vendorid"], "productid": x.get("productid") or None})

    def build_pci(x, old):
        if x["kind"] == "gpu":
            return _merge_device(local, expanded, x["name"], "gpu", {"gputype": "physical", "pci": x["address"]}, ("address",))
        return _merge_device(local, expanded, x["name"], "pci", {"address": x["address"]})

    cur_nics = [n for n in cur.get("nics") or []]
    sync("nic", w.get("nics"), cur_nics, build_nic, "network adapter")
    sync("disk", w.get("disks"), cur.get("disks") or [], build_disk, "drive")
    sync("usb", w.get("usb"), cur.get("usb") or [], build_usb, "USB device")
    sync("pci", w.get("pci"), cur.get("pci") or [], build_pci, "PCI device")
    if vm and "tpm" in w and bool(w["tpm"]) != bool(cur.get("tpm")):
        tname = next((dn for dn, d in expanded.items() if isinstance(d, dict) and d.get("type") == "tpm"), "tpm")
        if w["tpm"]:
            devices[tname] = {"type": "tpm"}
        else:
            remove(tname)
        changed.append("TPM %s" % ("added" if w["tpm"] else "removed"))

    if not changed:
        return {"ok": True, "message": "%s: nothing changed" % name, "changed": [], "notes": []}

    # VM passthrough and TPM can't be plugged into a running VM: say so before trying.
    if vm and running:
        hot = [c for c in changed if c.startswith(("added PCI", "removed PCI", "changed PCI", "TPM"))]
        if hot:
            return {"ok": False, "message": "Stop %s first. These can only change while the VM is off: %s" % (name, ", ".join(hot))}

    # What takes effect later.
    if any(c.startswith(("start with", "start order", "start delay", "stop order", "shutdown wait")) for c in changed):
        notes.append("start and stop settings are used the next time the server starts or shuts down")
    if running and any(c.startswith("changed network adapter") for c in changed):
        notes.append("a changed network adapter reconnects; a new fixed address shows up once %s asks for one again (restart it to be sure)" % name)
    if running and vm and any(c.startswith("disk size") for c in changed):
        notes.append("the bigger disk shows up inside the VM after a restart (and its partition may need growing)")
    if running and vm and any(c.startswith(("CPU ", "memory ")) for c in changed):
        notes.append("if the VM doesn't show the new CPU or memory size, restart it")
    restart = running and any(n.startswith(("the bigger", "a changed", "if the VM")) for n in notes)
    if w.get("dry_run"):
        return {"ok": True, "dry_run": True, "message": "%s: %s" % (name, ", ".join(changed)), "changed": changed,
                "notes": notes, "restart": restart}

    # New volumes first (nothing else has changed yet if this fails).
    made = []
    for d in w.get("disks") or []:
        if d.get("kind") == "new-volume":
            _, err = run_json([exe, "storage", "volume", "create", d["pool"], d["source"], "size=" + d["size"]] + pa, timeout=300)
            if err:
                return {"ok": False, "message": "couldn't create volume %s: %s" % (d["source"], err)}
            made.append((d["pool"], d["source"]))

    body = {"architecture": info.get("architecture"), "config": cfg, "devices": devices,
            "ephemeral": info.get("ephemeral", False), "profiles": info.get("profiles") or [],
            "stateful": info.get("stateful", False), "description": info.get("description") or ""}
    _, err = run_json([exe, "query", "-X", "PUT", "--wait", _inst_url(inst, proj), "--data", json.dumps(body)], timeout=600)
    if err:
        for pool, vol in made:
            run_json([exe, "storage", "volume", "delete", pool, vol] + pa, timeout=120)
        msg = err.split(": ", 1)[-1] if err.startswith(exe) else err
        msg = msg[7:] if msg.startswith("Error: ") else msg
        if running and ("running" in msg.lower() or "hotplug" in msg.lower() or "hot plug" in msg.lower()):
            msg += " (stop %s, then save again)" % name
        return {"ok": False, "message": msg}

    return {"ok": True, "message": "%s: %s" % (name, ", ".join(changed)), "changed": changed, "notes": notes,
            "restart": restart}


def _profile_devices(exe, info):
    """Device names that come from the instance's profiles."""
    names = set()
    for p in info.get("profiles") or []:
        proj = info.get("project")
        q = "?project=" + proj if proj and proj != "default" else ""
        prof, err = _incus_get(exe, "/1.0/profiles/%s%s" % (p, q), timeout=20)
        if isinstance(prof, dict):
            names.update((prof.get("devices") or {}).keys())
    return names


def docker_settings(name, source, wanted=None):
    """Docker and Podman: only the restart policy (start with the server), CPUs and memory."""
    exe = find_exe(source)
    if not exe:
        return {"ok": False, "message": "%s is not installed" % source}
    if not NAME_RE.match(name or "") or "/" in name:
        return {"ok": False, "message": "bad container name"}
    out, err = run_json([exe, "inspect", name], timeout=30)
    if err:
        return {"ok": False, "message": err}
    try:
        hc = (json.loads(out)[0] or {}).get("HostConfig") or {}
    except (ValueError, IndexError, AttributeError):
        return {"ok": False, "message": "bad answer from %s inspect" % source}
    pol = (hc.get("RestartPolicy") or {}).get("Name") or "no"
    cur = {"restart": pol if pol in ("no", "always", "unless-stopped", "on-failure") else "no",
           "cpus": (hc.get("NanoCpus") or 0) / 1e9, "memory_mib": int((hc.get("Memory") or 0) / 1024 / 1024)}
    if wanted is None:
        return {"ok": True, "name": name, "source": source, "type": "container", "docker": cur}
    cmd, changed = [exe, "update"], []
    r = wanted.get("restart")
    if r is not None and r != cur["restart"]:
        if r not in ("no", "always", "unless-stopped", "on-failure"):
            return {"ok": False, "message": "bad restart policy"}
        cmd.append("--restart=" + r)
        changed.append("restart policy %s" % r)
    c = wanted.get("cpus")
    if c is not None and c != cur["cpus"]:
        if not isinstance(c, (int, float)) or isinstance(c, bool) or not 0 <= c <= 512:
            return {"ok": False, "message": "bad CPU count"}
        cmd.append("--cpus=%g" % c)
        changed.append("CPUs %s" % (("%g" % c) if c else "no limit"))
    m = wanted.get("memory_mib")
    if m is not None and m != cur["memory_mib"]:
        if not isinstance(m, int) or isinstance(m, bool) or not (m == 0 or 6 <= m <= 4194304):
            return {"ok": False, "message": "bad memory size"}
        if m:
            cmd += ["--memory=%dm" % m, "--memory-swap=%dm" % (m * 2)]
        else:
            cmd += ["--memory=0", "--memory-swap=-1"]
        changed.append("memory %s" % (("%d MiB" % m) if m else "no limit"))
    if not changed:
        return {"ok": True, "message": "%s: nothing changed" % name, "changed": [], "notes": []}
    _, err = run_json(cmd + [name], timeout=60)
    if err:
        return {"ok": False, "message": err}
    return {"ok": True, "message": "%s: %s" % (name, ", ".join(changed)), "changed": changed, "notes": []}


def settings_main(name, source, apply_mode):
    if source in ("docker", "podman"):
        if not apply_mode:
            return docker_settings(name, source)
        try:
            wanted = json.loads(sys.stdin.readline() or "{}")
        except ValueError:
            return {"ok": False, "message": "bad request"}
        return docker_settings(name, source, wanted if isinstance(wanted, dict) else {})
    if not apply_mode:
        return instance_settings(name, source)
    try:
        wanted = json.loads(sys.stdin.readline() or "{}")
    except ValueError:
        return {"ok": False, "message": "bad request"}
    return apply_instance_settings(name, source, wanted)


# ---------------------------------------------------------------- top level
def uptime_seconds():
    if IS_WINDOWS:
        return serverstat_win.uptime_seconds()
    v = read("/proc/uptime")
    return int(float(v.split()[0])) if v else None


class Sampler:
    def __init__(self, instances=None, system=None, backups=None):
        self.instances = instances   # an InstanceWatcher, or None
        self.system = system         # a SystemWatcher, or None
        self.backups = backups       # a BackupWatcher, or None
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
            "network": mark_counted(rates(self.net, net, dt, ("rx_bps", "tx_bps"))),
        }
        if self.instances is not None and self.instances.enabled:
            # Only present when Incus or Docker is installed (older viewers ignore it).
            report["instances"], report["instance_errors"] = self.instances.snapshot()
            pools, insts = self.instances.pool_snapshot()
            if pools:
                # Storage pools with their instances nested in, for the Storage card.
                report["storage_pools"] = storage_tree(pools, insts, report["disks"])
            for i in report["instances"]:
                i.pop("_volume", None)
        if self.backups is not None:
            sets = self.backups.snapshot()
            if sets is not None:
                # Server backup folders, nested under their filesystem in the Storage card.
                report["backup_sets"] = attach_backup_sets(sets, report["disks"])
        if self.system is not None:
            sysinfo = self.system.snapshot()
            if sysinfo is not None:
                report["system"] = sysinfo   # failed services, pending updates, restart needed
        ipmi = read_ipmi()
        if ipmi is not None:
            report["ipmi"] = ipmi   # only once the root IPMI service is set up
        try:
            ups = ups_section()
        except Exception as e:
            ups = {"units": [], "errors": ["ups: %s" % e], "shutdown": {}}
        if ups is not None:
            report["ups"] = ups   # only once NUT is installed
        health = read_health()
        if health is not None:
            report["disk_health"] = health   # only once the root health timer is set up
        logins = read_logins()
        if logins is not None:
            report["logins"] = logins   # SSH logins, kept up to date by the recorder
        self.t, self.cpu, self.io, self.net = now, cpu, io, net
        return report


# ---------------------------------------------------------------- network connections
# The Network tab: who the server is talking to. Sockets come from ss (iproute2),
# speeds from ss's per-connection byte counters. Run as a normal user, ss only
# names the programs that user owns, so when the root helper is set up the feed
# comes from "serverperf-admin net-watch", which also reads the kernel's
# connection-tracking table: that is where VM and container traffic shows up,
# since it is forwarded through the server rather than made by it.
ADMIN_HELPER = "/usr/local/lib/serverperf/serverperf-admin"
NET_MAX_CONNS = 400


def _split_hostport(s):
    """'10.0.0.1:22', '[::ffff:10.0.0.1]:22', '*:*', '10.0.0.1%eno1:53' -> (host, port)."""
    host, _, port = s.rpartition(":")
    if host.startswith("[") and host.endswith("]"):
        host = host[1:-1]
    host = host.split("%", 1)[0]
    if host.lower().startswith("::ffff:") and "." in host:
        host = host[7:]
    if host in ("*", "0.0.0.0", "::"):
        host = "*"
    try:
        p = int(port)
    except ValueError:
        p = None
    return host, p


_PROC_RE = re.compile(r'\("([^"]*)",pid=(\d+)')
_UID_RE = re.compile(r"\buid:(\d+)")
_KV_RE = re.compile(r"\b(bytes_sent|bytes_acked|bytes_received|rtt):([\d.]+)")


def parse_ss(text):
    """Parse 'ss -tunapieH' (info lines start with whitespace and belong to the socket above)."""
    socks = []
    for line in (text or "").splitlines():
        if not line.strip():
            continue
        if line[0] in " \t":
            if socks:
                for k, v in _KV_RE.findall(line):
                    socks[-1][k] = float(v) if k == "rtt" else int(v)
            continue
        f = line.split()
        if len(f) < 6 or f[0] not in ("tcp", "udp"):
            continue
        rest = " ".join(f[6:])
        lh, lp = _split_hostport(f[4])
        rh, rp = _split_hostport(f[5])
        d = {"proto": f[0], "state": f[1], "local": lh, "lport": lp, "remote": rh, "rport": rp}
        procs = _PROC_RE.findall(rest)
        if procs:
            # Samba names its processes smbd[client ip], cut to 15 characters by the kernel.
            d["process"] = re.sub(r"\[.*$", "", procs[0][0]) or procs[0][0]
            d["pid"] = int(procs[0][1])
        m = _UID_RE.search(rest)
        if m:
            d["uid"] = int(m.group(1))
        m = _KV_RE.findall(rest)          # older ss prints the info on the same line
        for k, v in m:
            d[k] = float(v) if k == "rtt" else int(v)
        socks.append(d)
    return socks


_CT_KV = re.compile(r"\b(src|dst|sport|dport|bytes|packets)=(\S+)")


def parse_conntrack(text):
    """Parse 'conntrack -L -o extended' or /proc/net/nf_conntrack lines."""
    flows = []
    for line in (text or "").splitlines():
        f = line.split()
        proto = next((x for x in f[:4] if x in ("tcp", "udp", "icmp", "icmpv6", "sctp", "udplite", "dccp", "gre")), None)
        if not proto:
            continue
        state = next((x for x in f[3:6] if x.isupper() and "=" not in x and not x.startswith("[")), "")
        pairs = _CT_KV.findall(line)
        orig, reply = {}, {}
        for k, v in pairs:
            tgt = orig if k not in orig else reply
            tgt[k] = v
        if "src" not in orig or "src" not in reply:
            continue
        flows.append({"proto": proto, "state": state, "orig": orig, "reply": reply})
    return flows


def _ip_kind(ip):
    try:
        a = ipaddress.ip_address(ip)
    except ValueError:
        return "other"
    if a.is_loopback:
        return "loopback"
    if a.is_link_local:
        return "link"
    if a.is_private or a in ipaddress.ip_network("100.64.0.0/10"):
        return "lan"
    if a.is_multicast:
        return "multicast"
    return "internet"


def host_addresses():
    """{interface: [addresses]} for this server, from 'ip -o addr'."""
    out = {}
    exe = find_exe("ip")
    if not exe:
        return out
    txt, _ = run_json([exe, "-o", "addr", "show"], timeout=10)
    for line in (txt or "").splitlines():
        f = line.split()
        if len(f) >= 4 and f[2] in ("inet", "inet6"):
            out.setdefault(f[1].split("@")[0], []).append(f[3].split("/")[0])
    return out


def instance_addresses():
    """{ip: instance name} for Incus / LXD instances, so their traffic gets a name."""
    out = {}
    for exe in (find_exe("incus"), lxd_cli()):
        if not exe:
            continue
        txt, _ = run_json([exe, "list", "--format", "csv", "-c", "n46"], timeout=20)
        for row in csv.reader(_io.StringIO(txt or "")):
            if not row:
                continue
            for cell in row[1:]:
                for part in cell.splitlines():
                    ip = part.split(" ")[0].strip()
                    if ip:
                        out[ip] = row[0]
    return out


def instance_proxies():
    """{(proto, port): instance name} for Incus / LXD proxy devices, which listen on
    the server and hand connections to an instance. Those show up in ss as
    incusd (or lxd), so this names the instance behind them."""
    out = {}
    for exe in (find_exe("incus"), lxd_cli()):
        if not exe:
            continue
        txt, _ = run_json([exe, "list", "--all-projects", "--format", "json"], timeout=30)
        if not txt:
            txt, _ = run_json([exe, "list", "--format", "json"], timeout=30)
        try:
            data = json.loads(txt or "[]")
        except ValueError:
            continue
        for inst in data if isinstance(data, list) else []:
            devs = inst.get("expanded_devices") or inst.get("devices") or {}
            for dev in devs.values():
                if not isinstance(dev, dict) or dev.get("type") != "proxy":
                    continue
                proto, _, rest = str(dev.get("listen") or "").partition(":")
                ports = rest.rpartition(":")[2]
                for part in ports.split(","):
                    a, _, b = part.partition("-")
                    try:
                        lo, hi = int(a), int(b or a)
                    except ValueError:
                        continue
                    for port in range(lo, min(hi, lo + 1000) + 1):
                        out[(proto, port)] = inst.get("name")
    return out


class _Resolver:
    """Reverse DNS names for remote addresses, looked up in the background so a
    slow DNS server never holds up the list."""

    def __init__(self):
        self.names = {}
        self.queue = []
        self.lock = threading.Lock()
        self.wake = threading.Event()
        threading.Thread(target=self._run, daemon=True).start()

    def name(self, ip):
        with self.lock:
            if ip in self.names:
                return self.names[ip]
            if len(self.names) > 5000:
                self.names.clear()
            self.names[ip] = None
            self.queue.append(ip)
        self.wake.set()
        return None

    def _run(self):
        socket.setdefaulttimeout(3)
        while True:
            self.wake.wait()
            with self.lock:
                batch, self.queue = self.queue[:], []
                self.wake.clear()
            for ip in batch:
                try:
                    n = socket.gethostbyaddr(ip)[0]
                except (OSError, UnicodeError):
                    n = ""
                with self.lock:
                    self.names[ip] = n


class NetWatcher:
    """Builds the Network tab's report from successive ss / conntrack readings."""

    def __init__(self):
        self.prev_conn = {}
        self.prev_flow = {}
        self.prev_if = {}
        self.prev_t = None
        self.addrs = {}
        self.insts = {}
        self.proxies = {}
        self.maps_at = 0
        self.resolver = _Resolver()
        self.you = (os.environ.get("SSH_CLIENT") or "").split(" ")
        self.users = {}

    def _user(self, uid):
        if uid not in self.users:
            try:
                import pwd
                self.users[uid] = pwd.getpwuid(uid).pw_name
            except (KeyError, ImportError):
                self.users[uid] = str(uid)
        return self.users[uid]

    def _rate(self, prev, key, now, cur):
        p = prev.get(key)
        if p is None or cur is None or p[1] is None or now <= p[0] or cur < p[1]:
            return None
        return int((cur - p[1]) / (now - p[0]))

    def build(self, now, ss_text, ct=None, root=False, notes=None):
        if now - self.maps_at > 30:
            self.addrs = host_addresses()
            self.insts = instance_addresses()
            self.proxies = instance_proxies()
            self.maps_at = now
        mine = set(a for v in self.addrs.values() for a in v)
        notes = list(notes or [])

        # Interfaces
        cur_if = net_counters()
        ifs = []
        for name in sorted(cur_if):
            c = cur_if[name]
            p = self.prev_if.get(name)
            dt = now - self.prev_t if self.prev_t else 0
            e = {"name": name, "rx_total": c[0], "tx_total": c[1],
                 "rx_bps": max(0, int((c[0] - p[0]) / dt)) if p and dt > 0 else None,
                 "tx_bps": max(0, int((c[1] - p[1]) / dt)) if p and dt > 0 else None,
                 "state": read("/sys/class/net/%s/operstate" % name),
                 "speed_mbps": read_int("/sys/class/net/%s/speed" % name),
                 "master": os.path.basename(os.path.realpath("/sys/class/net/%s/master" % name))
                 if os.path.exists("/sys/class/net/%s/master" % name) else None,
                 "addresses": [a for a in self.addrs.get(name, []) if not a.startswith("fe80")]}
            if e["speed_mbps"] is not None and e["speed_mbps"] <= 0:
                e["speed_mbps"] = None
            ifs.append(e)
        mark_counted(ifs)
        self.prev_if = cur_if

        # Sockets
        socks = parse_ss(ss_text)
        listening, conns, cur_conn = [], [], {}
        listen_ports = set()
        time_wait = loopback = 0
        for s in socks:
            if s["state"] in ("LISTEN", "UNCONN") and (s["rport"] is None or s["remote"] == "*"):
                listen_ports.add((s["proto"], s["lport"]))
                if _ip_kind(s["local"]) == "loopback":
                    continue
                proxied = self.proxies.get((s["proto"], s["lport"])) if s.get("process") in ("incusd", "lxd", None) else None
                listening.append({"proto": s["proto"], "address": s["local"], "port": s["lport"],
                                  "process": ("%s (to %s)" % (s.get("process") or "proxy", proxied)) if proxied else s.get("process"),
                                  "pid": s.get("pid"),
                                  "user": self._user(s["uid"]) if "uid" in s else None})
        for s in socks:
            if s["state"] in ("LISTEN", "UNCONN") and (s["rport"] is None or s["remote"] == "*"):
                continue
            if s["state"] == "TIME-WAIT":
                time_wait += 1
                continue
            if _ip_kind(s["remote"]) == "loopback" or s["remote"] == s["local"]:
                loopback += 1
                continue
            key = (s["proto"], s["local"], s["lport"], s["remote"], s["rport"])
            sent = s.get("bytes_acked", s.get("bytes_sent"))
            recv = s.get("bytes_received")
            cur_conn[key] = (now, sent, recv)
            p = self.prev_conn.get(key)
            tx = self._rate({key: (p[0], p[1])} if p else {}, key, now, sent)
            rx = self._rate({key: (p[0], p[2])} if p else {}, key, now, recv)
            inbound = (s["proto"], s["lport"]) in listen_ports
            d = {"proto": s["proto"], "state": s["state"], "direction": "in" if inbound else "out",
                 "local": s["local"], "lport": s["lport"], "remote": s["remote"], "rport": s["rport"],
                 "where": "instance" if s["remote"] in self.insts else
                          "server" if s["remote"] in mine else _ip_kind(s["remote"]),
                 "instance": self.insts.get(s["remote"]),
                 "name": self.resolver.name(s["remote"]) if s["remote"] not in self.insts else None,
                 "process": s.get("process"), "pid": s.get("pid"),
                 "user": self._user(s["uid"]) if "uid" in s else None,
                 "rx_bps": rx, "tx_bps": tx, "rx_bytes": recv, "tx_bytes": sent,
                 "rtt_ms": s.get("rtt")}
            if len(self.you) >= 3 and s["remote"] == self.you[0] and str(s["rport"]) == self.you[1]:
                d["note"] = "this window's own connection"
            elif s.get("process") in ("sshd", "sshd-session") or (inbound and s["lport"] == 22):
                d["note"] = "SSH session"
            if inbound and s.get("process") in ("incusd", "lxd", None) and (s["proto"], s["lport"]) in self.proxies:
                d["proxy_to"] = self.proxies[(s["proto"], s["lport"])]
                d["note"] = "passed on to %s" % d["proxy_to"]
            conns.append(d)
        self.prev_conn = cur_conn

        # Forwarded traffic (VMs and containers), from connection tracking
        flows, cur_flow = [], {}
        ct_note = None
        if ct is not None:
            acct = ct.get("acct")
            for fl in parse_conntrack(ct.get("text")):
                o, r = fl["orig"], fl["reply"]
                osrc, odst, rsrc = o.get("src"), o.get("dst"), r.get("src")
                if _ip_kind(osrc) == "loopback":
                    continue
                if rsrc != odst and rsrc not in mine:
                    inside, outside, oport, out_dir = rsrc, osrc, o.get("dport"), False   # port forward into an instance
                elif odst in mine or osrc in mine or _ip_kind(odst) in ("multicast", "link"):
                    continue    # to or from the server itself: already listed from ss
                else:
                    inside, outside, oport, out_dir = osrc, odst, o.get("dport"), True
                key = (fl["proto"], osrc, o.get("sport"), odst, o.get("dport"))
                ob = int(o["bytes"]) if "bytes" in o else None
                rb = int(r["bytes"]) if "bytes" in r else None
                sent, recv = (ob, rb) if out_dir else (rb, ob)       # from the instance's side
                cur_flow[key] = (now, sent, recv)
                p = self.prev_flow.get(key)
                flows.append({
                    "proto": fl["proto"], "state": fl["state"], "direction": "out" if out_dir else "in",
                    "inside": inside, "instance": self.insts.get(inside),
                    "remote": outside, "rport": int(oport) if oport and oport.isdigit() else None,
                    "where": "server" if outside in mine else "instance" if outside in self.insts else _ip_kind(outside),
                    "name": self.resolver.name(outside) if outside not in mine and outside not in self.insts else None,
                    "tx_bps": self._rate({key: (p[0], p[1])} if p else {}, key, now, sent),
                    "rx_bps": self._rate({key: (p[0], p[2])} if p else {}, key, now, recv),
                    "tx_bytes": sent, "rx_bytes": recv})
            self.prev_flow = cur_flow
            if not acct:
                ct_note = "acct_off"
        elif root:
            ct_note = "no_conntrack"

        def total(x):
            return (x.get("rx_bps") or 0) + (x.get("tx_bps") or 0)

        conns.sort(key=lambda x: (-total(x), x["state"] != "ESTAB", x["remote"]))
        flows.sort(key=lambda x: (-total(x), x["instance"] or x["inside"]))

        programs = {}
        for c in conns:
            k = ("VM/container: " + c["proxy_to"]) if c.get("proxy_to") else c["process"] or ("?" if not root else "kernel")
            g = programs.setdefault(k, {"process": k, "connections": 0, "rx_bps": 0, "tx_bps": 0})
            g["connections"] += 1
            g["rx_bps"] += c["rx_bps"] or 0
            g["tx_bps"] += c["tx_bps"] or 0
        for f in flows:
            k = "VM/container: " + (f["instance"] or f["inside"])
            g = programs.setdefault(k, {"process": k, "connections": 0, "rx_bps": 0, "tx_bps": 0, "instance": True})
            g["connections"] += 1
            g["rx_bps"] += f["rx_bps"] or 0
            g["tx_bps"] += f["tx_bps"] or 0

        self.prev_t = now
        return {
            "version": VERSION, "host": socket.gethostname(), "time": int(now),
            "root": root, "you": self.you[0] if self.you and self.you[0] else None,
            "interfaces": ifs,
            "connections": conns[:NET_MAX_CONNS], "connections_total": len(conns),
            "forwarded": flows[:NET_MAX_CONNS], "forwarded_total": len(flows),
            "conntrack": ct_note,
            "listening": sorted(listening, key=lambda x: (x["port"] or 0, x["proto"])),
            "programs": sorted(programs.values(), key=lambda g: (-(g["rx_bps"] + g["tx_bps"]), -g["connections"])),
            "time_wait": time_wait, "loopback": loopback,
            "notes": notes,
        }

    def feed(self, interval):
        """Yield one report per interval, forever. Uses the root helper when it is
        set up (programs of every user, plus VM/container traffic), else ss as this user."""
        interval = max(1, min(30, int(round(interval))))
        notes = []
        helper = None
        if os.path.exists(ADMIN_HELPER) and find_exe("sudo"):
            try:
                helper = subprocess.Popen([find_exe("sudo"), "-n", ADMIN_HELPER, "net-watch", str(interval)],
                                          stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, stdin=subprocess.DEVNULL,
                                          universal_newlines=True)
            except OSError:
                helper = None
        if helper is not None:
            notes = ["helper_denied"]       # sudo refused (no rule yet): run the server update
            try:
                for line in helper.stdout:
                    try:
                        d = json.loads(line)
                    except ValueError:
                        continue
                    if "ss" not in d:
                        notes = ["helper_old"]          # helper predates net-watch: run the server update
                        break
                    notes = []
                    ct = {"text": d.get("ct"), "acct": d.get("ct_acct")} if d.get("ct") is not None else None
                    yield self.build(d.get("t") or time.time(), d.get("ss"), ct, root=True, notes=[] if d.get("ct_tool") or ct else ["no_conntrack_tool"])
            finally:
                try:
                    helper.kill()
                except OSError:
                    pass
        else:
            notes = ["no_helper"]
        ss = find_exe("ss")
        if not ss:
            yield self.build(time.time(), "", notes=notes + ["no_ss"])
            return
        while True:
            start = time.time()
            txt, _ = run_json([ss, "-tunapieH"], timeout=20, any_exit=True)
            yield self.build(start, txt, notes=notes)
            time.sleep(max(0.2, interval - (time.time() - start)))


def network_main(interval, stream):
    w = NetWatcher()
    first = True
    for r in w.feed(interval if stream else 1):
        if not stream:
            if first:          # the first reading has no speeds yet
                first = False
                continue
            print(json.dumps(r, indent=2))
            return
        sys.stdout.write(json.dumps(r, separators=(",", ":")) + "\n")
        sys.stdout.flush()


# ---------------------------------------------------------------- SSH logins
# Login watch: who logged in over SSH, from where, and failed attempts. The
# recorder reads sshd's lines from the journal every RECORD_INTERVAL and keeps
# ~/serverperf/logins.json up to date; the live stream and the app read that
# file. A login by a user name from an address it never logged in from before
# raises an "ssh_new:USER@ADDRESS" alert for an hour (Discord, pop-up, Mute);
# failed attempts raise one "ssh_failed" alert per burst (count over the last
# LOGIN_FAILED_WINDOW seconds), not one per try. The first run marks every
# login already in the journal as known, so nothing old alerts.
LOGINS_FILE = os.path.expanduser("~/serverperf/logins.json")
LOGINS_STATE = os.path.expanduser("~/serverperf/logins-state.json")
SSH_IDENTS = ("sshd", "sshd-session", "sshd-auth")   # OpenSSH 9.8+ logs as sshd-session / sshd-auth
LOGIN_KEEP_DAYS = 7          # successful logins listed this far back
LOGIN_FAILED_KEEP = 86400    # failed attempts listed this far back
LOGIN_FAILED_WINDOW = 600    # the ssh_failed alert counts tries in this window
LOGIN_NEW_HOLD = 3600        # a new-address alert stays up this long
LOGINS_STALE = 180           # older logins.json (recorder stopped) gives no alerts

J_LINE_RE = re.compile(r"^(\d+(?:\.\d+)?) \S+ ([\w.-]+)(?:\[\d+\])?: (.*)$")
SSH_ACCEPT_RE = re.compile(r"^Accepted (\S+) for (\S+) from (\S+) port (\d+)(?: ssh2)?(?::\s*(\S+)(?: (\S+))?)?")
SSH_FAILED_RE = re.compile(r"^Failed (\S+) for (invalid user )?(.*?) from (\S+) port (\d+)")
SSH_INVALID_RE = re.compile(r"^Invalid user (.*?) from (\S+) port (\d+)")
SSH_CLOSED_RE = re.compile(r"^(?:Connection closed by|Disconnected from|Disconnecting) (?:authenticating|invalid) user (.*?) (\S+) port (\d+)")
SSH_MAXAUTH_RE = re.compile(r"maximum authentication attempts exceeded for (?:invalid user )?(.*?) from (\S+) port (\d+)")


def parse_ssh_line(msg):
    """One sshd message -> ("ok", user, ip, port, method, key) | ("fail", user, ip, port, try?) | None."""
    m = SSH_ACCEPT_RE.match(msg)
    if m:
        key = None
        if m.group(5) and m.group(6):
            key = "%s %s" % (m.group(5), m.group(6))   # "ED25519 SHA256:..."
        return ("ok", m.group(2), m.group(3), m.group(4), m.group(1), key)
    m = SSH_FAILED_RE.match(msg)
    if m:
        return ("fail", m.group(3), m.group(4), m.group(5), True)
    m = SSH_INVALID_RE.match(msg)
    if m:
        return ("fail", m.group(1), m.group(2), m.group(3), False)
    m = SSH_CLOSED_RE.match(msg)
    if m:
        return ("fail", m.group(1), m.group(2), m.group(3), False)
    m = SSH_MAXAUTH_RE.search(msg)
    if m:
        return ("fail", m.group(1), m.group(2), m.group(3), False)
    return None


def ssh_journal_cmd(since):
    cmd = ["journalctl", "--no-pager", "-q", "-o", "short-unix", "--since", "@%d" % int(since)]
    for t in SSH_IDENTS:
        cmd += ["-t", t]
    return cmd


def read_ssh_journal(since, use_helper=False):
    """sshd's journal lines since an epoch time: (lines, mode, error). Reads the
    journal directly when this user may (Ubuntu's adm group), else through the
    root helper's read-only ssh-log action."""
    if not use_helper:
        exe = find_exe("journalctl")
        if not exe:
            return [], None, "journalctl not found"
        try:
            p = subprocess.run([exe] + ssh_journal_cmd(since)[1:], capture_output=True, text=True, timeout=60)
        except (OSError, subprocess.SubprocessError) as e:
            return [], None, "journalctl: %s" % e
        err = p.stderr or ""
        if "not seeing messages" not in err and "insufficient permissions" not in err.lower() and \
                "No journal files were opened" not in err:
            return p.stdout.splitlines(), "journal", None
    sudo = find_exe("sudo")
    if not (sudo and os.path.exists(ADMIN_HELPER)):
        return [], None, ("this user can't read the system journal: add it to the adm group "
                          "(sudo usermod -aG adm $USER) or run the server update to set up the admin helper")
    try:
        p = subprocess.run([sudo, "-n", ADMIN_HELPER, "ssh-log", str(int(since))], capture_output=True, text=True, timeout=90)
    except (OSError, subprocess.SubprocessError) as e:
        return [], None, "ssh-log: %s" % e
    if p.returncode != 0:
        msg = (p.stderr or p.stdout or "").strip().splitlines()
        return [], None, "the admin helper couldn't read the log (%s); run the server update" % (msg[-1][:200] if msg else "code %d" % p.returncode)
    return p.stdout.splitlines(), "helper", None


class LoginWatcher:
    """Reads sshd's log lines as they arrive and keeps logins.json current."""

    def __init__(self, path=LOGINS_FILE, state_path=LOGINS_STATE, reader=read_ssh_journal):
        self.path = path
        self.state_path = state_path
        self.reader = reader
        self.use_helper = False
        self.mode = None
        self.error = None
        self.since = None
        self.seen_at_edge = set()   # lines at the last second read, so they aren't counted twice
        self.logins = []            # {t, user, ip, method, key}
        self.fails = {}             # (ip, port) -> {t, last, ip, users, tries}
        st = _read_json(state_path, {})
        self.known = st.get("known") if isinstance(st.get("known"), dict) else {}
        self.new = [n for n in st.get("new") or [] if isinstance(n, dict)]
        self.seeded = bool(st.get("seeded"))

    def start(self, period=15):
        threading.Thread(target=self.loop, args=(period,), daemon=True).start()
        return self

    def loop(self, period):
        while True:
            try:
                self.poll(time.time())
            except Exception as e:   # never take the recorder down
                self.error = "login watch: %s" % e
                try:
                    self.write(time.time())
                except OSError:
                    pass
            time.sleep(period)

    def poll(self, now):
        first = self.since is None
        since = now - LOGIN_KEEP_DAYS * 86400 if first else self.since
        lines, mode, err = self.reader(since, self.use_helper)
        if mode == "helper":
            self.use_helper = True
        self.mode, self.error = mode or self.mode, err
        if err is None:
            self.feed(lines, now, alert=self.seeded)
            if not self.seeded:
                self.seeded = True   # everything in the journal so far counts as known
                self.save_state()
            if self.since is None:
                self.since = since
                self.seen_at_edge = set()
        self.prune(now)
        self.write(now)

    def feed(self, lines, now, alert=True):
        prev = int(self.since or 0)
        top = self.since or 0
        edge = set(self.seen_at_edge)
        changed = False
        for ln in lines:
            m = J_LINE_RE.match(ln)
            if not m or m.group(2) not in SSH_IDENTS:
                continue
            t = float(m.group(1))
            if int(t) == prev and ln in self.seen_at_edge:
                continue   # read last time already (--since is to the whole second)
            if int(t) > int(top):
                edge = set()
            if t > top:
                top = t
            if int(t) == int(top):
                edge.add(ln)
            ev = parse_ssh_line(m.group(3))
            if ev is None:
                continue
            if ev[0] == "ok":
                _, user, ip, port, method, key = ev
                self.logins.append({"t": t, "user": user, "ip": ip, "method": method, "key": key})
                k = "%s@%s" % (user, ip)
                kn = self.known.get(k)
                if kn is None:
                    self.known[k] = {"first": int(t), "last": int(t)}
                    changed = True
                    if alert:
                        self.new.append({"user": user, "ip": ip, "t": int(t), "found": int(now),
                                         "method": method, "key": key})
                elif t - kn.get("last", 0) > 3600:
                    kn["last"] = int(t)   # saved now and then, not on every login
                    changed = True
            else:
                _, user, ip, port, is_try = ev
                f = self.fails.get((ip, port))
                if f is None:
                    f = self.fails[(ip, port)] = {"t": t, "last": t, "ip": ip, "users": [], "tries": 0}
                f["last"] = t
                if user and user not in f["users"] and len(f["users"]) < 5:
                    f["users"].append(user)
                if is_try:
                    f["tries"] += 1
        self.since = top or None
        self.seen_at_edge = edge
        if changed:
            self.save_state()

    def prune(self, now):
        self.logins = [x for x in self.logins if now - x["t"] < LOGIN_KEEP_DAYS * 86400]
        for k in [k for k, f in self.fails.items() if now - f["last"] > LOGIN_FAILED_KEEP]:
            del self.fails[k]
        n = len(self.new)
        self.new = [x for x in self.new if now - x.get("found", 0) < LOGIN_NEW_HOLD]
        if len(self.new) != n:
            self.save_state()

    def save_state(self):
        _write_json(self.state_path, {"seeded": self.seeded, "known": self.known, "new": self.new})

    def report(self, now):
        srcs = {}
        for x in self.logins:
            s = srcs.get((x["user"], x["ip"]))
            if s is None:
                s = srcs[(x["user"], x["ip"])] = {"user": x["user"], "ip": x["ip"], "kind": _ip_kind(x["ip"]),
                                                  "count": 0, "today": 0, "first": int(x["t"]), "methods": []}
                kn = self.known.get("%s@%s" % (x["user"], x["ip"]))
                if kn:
                    s["known_since"] = kn.get("first")
            s["count"] += 1
            if now - x["t"] < 86400:
                s["today"] += 1
            s["last"] = int(x["t"])
            if x["method"] not in s["methods"]:
                s["methods"].append(x["method"])
            if x.get("key"):
                s["key"] = x["key"]
        sources = sorted(srcs.values(), key=lambda s: -s["last"])
        new_keys = {(n["user"], n["ip"]) for n in self.new}
        for s in sources:
            if (s["user"], s["ip"]) in new_keys:
                s["new"] = True
        by_ip = {}
        recent = 0
        recent_ips = set()
        for f in self.fails.values():
            tries = max(1, f["tries"])
            if now - f["last"] < LOGIN_FAILED_WINDOW:
                recent += tries
                recent_ips.add(f["ip"])
            b = by_ip.get(f["ip"])
            if b is None:
                b = by_ip[f["ip"]] = {"ip": f["ip"], "kind": _ip_kind(f["ip"]), "tries": 0, "recent": 0,
                                      "first": int(f["t"]), "last": int(f["last"]), "users": []}
            b["tries"] += tries
            if now - f["last"] < LOGIN_FAILED_WINDOW:
                b["recent"] += tries
            b["first"] = min(b["first"], int(f["t"]))
            b["last"] = max(b["last"], int(f["last"]))
            for u in f["users"]:
                if u not in b["users"] and len(b["users"]) < 6:
                    b["users"].append(u)
        failed = sorted(by_ip.values(), key=lambda b: (-b["recent"], -b["tries"], -b["last"]))
        return {
            "time": int(now), "source": self.mode, "error": self.error,
            "days": LOGIN_KEEP_DAYS, "window": LOGIN_FAILED_WINDOW,
            "logins_today": sum(s["today"] for s in sources),
            "sources": sources[:40],
            "failed_recent": recent, "failed_recent_ips": len(recent_ips),
            "failed_24h": sum(b["tries"] for b in failed), "failed_ips_24h": len(failed),
            "failed": failed[:25],
            "new": [dict(n) for n in self.new],
        }

    def write(self, now):
        _write_json(self.path, self.report(now))


def read_logins(path=LOGINS_FILE):
    """logins.json as the recorder last wrote it, with its age; None if there is none."""
    d = _read_json(path, {})
    if not d:
        return None
    d["age_seconds"] = max(0, int(time.time() - (d.get("time") or 0)))
    return d


def login_alert_text(n):
    how = n.get("method") or "?"
    if n.get("key"):
        how += " " + n["key"].split()[0]
    return "New SSH login: %s from %s (%s, %s) at %s, first time from this address" % (
        n.get("user"), n.get("ip"), {"lan": "local network", "internet": "internet"}.get(_ip_kind(n.get("ip", "")), "other"),
        how, clock(n.get("t"), date=time.time() - (n.get("t") or 0) > 20 * 3600))


def summarize_logins(lg, put):
    if lg.get("error") or lg.get("age_seconds", 0) > LOGINS_STALE:
        return   # recorder stopped or can't read the log: no alerts from old numbers
    n = lg.get("failed_recent") or 0
    put("ssh_failed", n)
    top = (lg.get("failed") or [None])[0]
    HEALTH_TEXT["ssh_failed"] = "%d failed SSH login%s in %d min from %d address%s%s" % (
        n, "" if n == 1 else "s", (lg.get("window") or LOGIN_FAILED_WINDOW) // 60,
        lg.get("failed_recent_ips") or 0, "" if lg.get("failed_recent_ips") == 1 else "es",
        " (most from %s: %d tr%s as %s)" % (top["ip"], top["recent"], "y" if top["recent"] == 1 else "ies",
                                            ", ".join(top["users"][:4]) or "?") if top and top.get("recent") else "")
    for x in lg.get("new") or []:
        k = "ssh_new:%s@%s" % (x.get("user"), x.get("ip"))
        put(k, 1)
        HEALTH_TEXT[k] = login_alert_text(x)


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
    h = r.get("disk_health")
    if h:
        summarize_health(h, put)
    sy = r.get("system")
    if sy:
        summarize_system(sy, put)
    ip = r.get("ipmi")
    if ip:
        summarize_ipmi(ip, put)
    up = r.get("ups")
    if up:
        summarize_ups(up, put)
    lg = r.get("logins")
    if lg:
        summarize_logins(lg, put)
    put("io_read", sum(x["read_bps"] for x in r["disk_io"]))
    put("io_write", sum(x["write_bps"] for x in r["disk_io"]))
    put("net_rx", net_total(r["network"], "rx_bps"))
    put("net_tx", net_total(r["network"], "tx_bps"))
    return out


# Alert messages for health keys, which are states rather than amounts.
HEALTH_TEXT = {}
# What a count alert is made of (failed_units -> unit names), so a mute covers
# only the problems that were there when it was muted.
ALERT_PARTS = {}


def summarize_health(h, put):
    for c in h.get("controllers") or []:
        k = "raid_ctrl:%s" % c["id"]
        put(k, c.get("ok"))
        HEALTH_TEXT[k] = "%s status: %s" % (c.get("model"), c.get("status"))
        b = c.get("battery")
        if b:
            k = "raid_battery:%s" % c["id"]
            put(k, b.get("ok"))
            HEALTH_TEXT[k] = "RAID cache battery (%s): %s" % (b.get("type"), b.get("state"))
    for v in h.get("volumes") or []:
        k = "raid:%s" % v["id"]
        put(k, v.get("ok"))
        HEALTH_TEXT[k] = "RAID volume %s (%s, %s) is %s" % (
            v.get("name") or v["id"], v.get("raid"), v.get("size"), (v.get("state") or "?").lower())
    for d in h.get("drives") or []:
        slot = d["slot"]
        put("drive:" + slot, d.get("ok"))
        put("drive_temp:" + slot, d.get("temp_c"))
        put("drive_err:" + slot, d.get("media_errors"))
        what = (d.get("state") or "?").lower() if d.get("ok") == 2 or d.get("state") not in ("Online", "Hot spare", "JBOD", "Unconfigured (good)") else "warning"
        HEALTH_TEXT["drive:" + slot] = "Drive %s (%s) %s%s" % (
            slot, d.get("model") or "?", "is " + what if what != "warning" else "needs attention",
            ": " + ", ".join(d["problems"]) if d.get("problems") else "")
    if h.get("age_seconds") is not None:
        put("health_age", h["age_seconds"])
        HEALTH_TEXT["health_age"] = "Disk health check last ran %d min ago (is serverperf-health.timer running?)" % (h["age_seconds"] // 60)


BACKUP_UNIT_RE = re.compile(r"backup|restic|borg|rsnapshot|duplicati|duplicity|rclone|kopia|bacula|urbackup|timeshift|vzdump|zfs-auto-snapshot|sanoid|syncoid", re.I)


def is_backup_unit(u):
    """A failed systemd unit that looks like a backup job (by its name or description)."""
    return bool(BACKUP_UNIT_RE.search(u.get("unit", "")) or BACKUP_UNIT_RE.search(u.get("description", "")))


def summarize_system(sy, put):
    if "failed_units" in sy:
        units = sy["failed_units"]
        put("failed_units", len(units))
        ALERT_PARTS["failed_units"] = sorted(u["unit"] for u in units)
        HEALTH_TEXT["failed_units"] = "%d failed service%s: %s" % (
            len(units), "" if len(units) == 1 else "s", ", ".join(u["unit"] for u in units[:4]) + (" ..." if len(units) > 4 else ""))
        bk = [u for u in units if is_backup_unit(u)]
        put("backup_failed", len(bk))
        HEALTH_TEXT["backup_failed"] = "Backup failed: %s" % ", ".join(
            (u.get("description") or u["unit"]) + ("" if not u.get("description") else " (%s)" % u["unit"]) for u in bk[:3])
    if sy.get("updates") is not None:
        put("updates", sy["updates"])
        put("security_updates", sy.get("security_updates") or 0)
        HEALTH_TEXT["security_updates"] = "%d security update%s waiting (%d updates in all)" % (
            sy.get("security_updates") or 0, "" if sy.get("security_updates") == 1 else "s", sy["updates"])
    if "reboot_required" in sy:
        put("reboot_required", 1 if sy["reboot_required"] else 0)
        pk = sy.get("reboot_pkgs") or []
        HEALTH_TEXT["reboot_required"] = "Restart needed to finish updates" + (" (%s)" % ", ".join(pk[:3]) if pk else "")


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
    last = db.execute("SELECT MAX(t) FROM samples").fetchone()[0]
    still_open = dict(db.execute("SELECT key, level FROM alerts WHERE ended IS NULL").fetchall())
    # Alerts left open by a previous run (stopped, rebooted) end now.
    db.execute("UPDATE alerts SET ended = ? WHERE ended IS NULL", (int(time.time()),))
    db.commit()
    engine = AlertEngine(alerts_path or DEFAULT_ALERTS_FILE)
    discord = DiscordNotifier(quiet=still_open)
    discord.started(last)
    weekly = WeeklyReporter(discord)
    if IS_WINDOWS:
        s = serverstat_win.WinSampler(nvidia_gpus, watch_updates=True)
    else:
        LoginWatcher().start(interval)
        s = Sampler(InstanceWatcher(max(5.0, interval)).start(), SystemWatcher().start())
    time.sleep(min(interval, 1.0))
    try:
        record_loop(db, engine, s, interval, discord, weekly)
    finally:
        discord.stopping()
        # Stopped (service stop, shutdown): alerts can't be watched any more.
        try:
            db.execute("UPDATE alerts SET ended = ? WHERE ended IS NULL", (int(time.time()),))
            db.commit()
        except sqlite3.Error:
            pass


def record_loop(db, engine, s, interval, discord=None, weekly=None):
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
                if discord:
                    discord.alert_events(events)
            roll_up(db, start)
            if start - last_prune > 3600:
                prune(db, start)
                last_prune = start
            if weekly:
                weekly.tick(db, start)
        except sqlite3.Error as e:
            sys.stderr.write("serverstat: database error: %s\n" % e)
        time.sleep(max(0.0, interval - (time.time() - start)))


def parse_span(s):
    units = {"s": 1, "m": 60, "h": 3600, "d": 86400, "w": 604800, "y": 31536000}
    s = s.strip().lower()
    if s and s[-1] in units:
        return int(float(s[:-1]) * units[s[-1]])
    return int(float(s))


def band_key(k):
    """History keys that also get a min-max band per point: CPU use and temperatures."""
    return k == "cpu" or k == "cpu_temp" or k.startswith(("temp:", "drive_temp:", "ipmi_temp:")) or \
        (k.startswith("gpu") and k.endswith("_temp"))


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
    lows, highs = {}, {}  # per-point min/max for band keys, so averaged lines keep their short peaks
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
            if band_key(k):
                if k not in lows:
                    lows[k], highs[k] = [None] * points, [None] * points
                lw, hw = lows[k], highs[k]
                lw[i] = lo if lw[i] is None else min(lw[i], lo)
                hw[i] = hi if hw[i] is None else max(hw[i], hi)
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
        # Only where a point covers several readings; otherwise the band is the line itself.
        "bands": {k: {"lo": [None if v is None else round(v, 2) for v in lows[k]],
                      "hi": [None if v is None else round(v, 2) for v in highs[k]]} for k in lows} if step > (RECORD_INTERVAL if use_raw else ROLLUP) else {},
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
    # Disk health (states: 0 ok, 1 needs attention, 2 failed)
    {"metric": "raid:*", "warn": 1, "crit": 2, "for": 0, "hysteresis": 0},
    {"metric": "drive:*", "warn": 1, "crit": 2, "for": 0, "hysteresis": 0},
    {"metric": "raid_ctrl:*", "warn": 1, "crit": 2, "for": 0, "hysteresis": 0},
    {"metric": "raid_battery:*", "warn": 1, "crit": 2, "for": 0, "hysteresis": 0},
    {"metric": "drive_temp:*", "warn": 50, "crit": 60, "for": 300},
    {"metric": "health_age", "warn": 1800, "for": 0, "hysteresis": 0},
    # Services and updates
    {"metric": "backup_failed", "warn": 1, "for": 0, "hysteresis": 0},
    {"metric": "failed_units", "warn": 1, "for": 60, "hysteresis": 0},
    {"metric": "security_updates", "warn": 1, "for": 86400, "hysteresis": 0},
    {"metric": "reboot_required", "warn": 1, "for": 86400, "hysteresis": 0},
    # IPMI: the iDRAC's own thresholds (0 ok, 1 non-critical, 2 critical)
    {"metric": "ipmi_status:*", "warn": 1, "crit": 2, "for": 30, "hysteresis": 0},
    {"metric": "ipmi_age", "warn": 300, "for": 0, "hysteresis": 0},
    # Power: power supplies (from the iDRAC) and the UPS (from NUT)
    {"metric": "psu:*", "warn": 1, "crit": 2, "for": 30, "hysteresis": 0},
    {"metric": "psu_redundancy", "warn": 1, "for": 30, "hysteresis": 0},
    {"metric": "ups_on_battery:*", "warn": 1, "for": 10, "hysteresis": 0},
    {"metric": "ups_low_battery:*", "crit": 1, "for": 0, "hysteresis": 0},
    {"metric": "ups_replace_battery:*", "warn": 1, "for": 0, "hysteresis": 0},
    {"metric": "ups_overload:*", "warn": 1, "for": 10, "hysteresis": 0},
    {"metric": "ups_lost:*", "warn": 1, "for": 60, "hysteresis": 0},
    # SSH logins: failed tries in the last 10 minutes, and a login from a new address
    {"metric": "ssh_failed", "warn": 20, "for": 0, "hysteresis": 10},
    {"metric": "ssh_new:*", "warn": 1, "for": 0, "hysteresis": 0},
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
    if isinstance(data, dict) and isinstance(data.get("overrides"), dict):
        return apply_overrides(data["overrides"]), None
    rules = data.get("rules") if isinstance(data, dict) else data
    if not isinstance(rules, list):
        return DEFAULT_RULES, "%s has no \"rules\" list, using default alert rules" % path
    return [r for r in rules if isinstance(r, dict) and r.get("metric")], None


def apply_overrides(overrides):
    """The default rules with changes from the desktop app's settings page:
    {metric: {"warn": n, "crit": n, "for": s, "enabled": bool}}. Rules added
    in later versions still apply, since only the changes are stored."""
    out = []
    for rule in DEFAULT_RULES:
        o = overrides.get(rule["metric"])
        if not isinstance(o, dict):
            out.append(rule)
            continue
        if o.get("enabled") is False:
            continue
        rule = dict(rule)
        for k in ("warn", "crit", "for"):
            if k in o:
                if o[k] is None:
                    rule.pop(k, None)
                elif isinstance(o[k], (int, float)) and not isinstance(o[k], bool):
                    rule[k] = o[k]
        if rule.get("warn") is None and rule.get("crit") is None:
            continue
        out.append(rule)
    return out


def alert_config(path):
    try:
        with open(path) as f:
            data = json.load(f)
    except (OSError, ValueError):
        data = None
    rules, err = load_rules(path)
    return {"rules": rules, "defaults": DEFAULT_RULES,
            "overrides": data.get("overrides") if isinstance(data, dict) and isinstance(data.get("overrides"), dict) else None,
            "custom_rules": isinstance(data, (list, dict)) and not (isinstance(data, dict) and "overrides" in data),
            "error": err}


def set_alert_config(path, b64):
    import base64
    overrides = json.loads(base64.b64decode(b64).decode("utf-8"))
    if not isinstance(overrides, dict):
        raise ValueError("overrides must be an object")
    known = {r["metric"] for r in DEFAULT_RULES}
    overrides = {k: v for k, v in overrides.items() if k in known and isinstance(v, dict)}
    d = os.path.dirname(path)
    if d:
        os.makedirs(d, exist_ok=True)
    tmp = path + ".tmp"
    with open(tmp, "w") as f:
        json.dump({"overrides": overrides}, f, indent=2)
    os.replace(tmp, path)
    return alert_config(path)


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
    if k.startswith("drive_temp:"):
        return "Drive " + k[11:] + " temperature"
    if k.startswith("ipmi_temp:"):
        return k[10:]
    if k.startswith("fan:"):
        return k[4:]
    if k == "power":
        return "Power draw"
    if k.startswith("ups_"):
        part, _, n = k[4:].partition(":")
        return "UPS %s %s" % (n, {"charge": "battery", "runtime": "runtime left", "load": "load",
                                 "power": "power draw", "input_v": "input voltage"}.get(part, part.replace("_", " ")))
    if k.startswith("gpu"):
        n, _, part = k[3:].partition("_")
        return "GPU%s %s" % (n, {"temp": "temperature", "vram": "VRAM", "": "usage"}.get(part, part))
    return k


def fmt_value(k, v):
    if k == "cpu_temp" or k.startswith("temp:") or k.endswith("_temp") or k.startswith("drive_temp:") or k.startswith("ipmi_temp:"):
        return "%.0f°C" % v
    if k.startswith("disk_free:") or k == "mem_used":
        return human(v)
    if k == "load":
        return "%.2f" % v
    if k.startswith("fan:"):
        return "%.0f RPM" % v
    if k == "power" or k.startswith("ups_power:"):
        return "%.0f W" % v
    if k.startswith("ups_runtime:"):
        return _mins(v)
    if k.startswith("ups_input_v:"):
        return "%.0f V" % v
    return "%.0f%%" % v


# Muted ("known") alerts: {key: {"level": "warn", "at": t, "message": ...}}.
# A muted alert stays quiet while it is at that level or below; it speaks up
# again if it gets worse, and the mute is dropped once the alert has stayed
# clear for a while, so the same problem coming back much later alerts as usual.
# A reading that is missing for a moment (a viewer just started and the
# services check hasn't finished, an ipmitool hiccup, a restart) never drops
# a mute: only a long, steady clear does.
ACKS_FILE = os.path.expanduser("~/serverperf/alert-acks.json")
LEVELS = {None: 0, "warn": 1, "crit": 2}
MUTE_CLEAR_DROP = 15 * 60       # clear this long (readings present, fine) -> mute dropped
MUTE_GONE_DROP = 7 * 86400      # reading missing this long -> mute dropped


def load_acks(path):
    try:
        with open(path) as f:
            data = json.load(f)
    except (OSError, ValueError):
        return {}
    return {k: v for k, v in data.items() if isinstance(v, dict) and v.get("level") in ("warn", "crit")} \
        if isinstance(data, dict) else {}


def save_acks(path, acks):
    d = os.path.dirname(path)
    if d:
        os.makedirs(d, exist_ok=True)
    tmp = "%s.%d.tmp" % (path, os.getpid())
    with open(tmp, "w") as f:
        json.dump(acks, f, indent=2)
    os.replace(tmp, path)


def ack_alert(key, level, message="", path=ACKS_FILE):
    """Mute one alert (level "warn"/"crit"), or unmute it (level "off")."""
    acks = load_acks(path)
    if level == "off":
        acks.pop(key, None)
    elif level in ("warn", "crit"):
        acks[key] = {"level": level, "at": int(time.time()), "message": message or ""}
    else:
        raise ValueError("level must be warn, crit or off")
    save_acks(path, acks)
    return {"ok": True, "muted": [dict(v, key=k) for k, v in sorted(acks.items())]}


class AlertEngine:
    def __init__(self, path=DEFAULT_ALERTS_FILE, acks_path=None):
        self.path = path
        self.mtime = None
        self.rules = DEFAULT_RULES
        self.state = {}   # key -> {"pending": t, "level": str, "since": t, ...}
        self.acks_path = acks_path or os.path.join(os.path.dirname(path) or ".", "alert-acks.json")
        self.acks_mtime = None
        self.acks = {}
        self.clear_since = {}  # muted key -> when it was first seen clear (or missing) in a row
        self.muted = []   # alerts quiet because they were muted, for the app to list
        self.reload()

    def reload_acks(self):
        try:
            m = os.path.getmtime(self.acks_path)
        except OSError:
            m = None
        if m != self.acks_mtime:
            self.acks_mtime = m
            self.acks = load_acks(self.acks_path) if m else {}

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
        self.reload_acks()
        events = []
        seen = set()
        muted, unmute, named = [], [], []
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
            ack = self.acks.get(k)
            if ack:
                if level is None:
                    # Cleared: once it stays clear for a while the next time is a
                    # new problem. Until then a flap back keeps the mute.
                    since = self.clear_since.setdefault(k, now)
                    if now - since >= MUTE_CLEAR_DROP:
                        unmute.append(k)
                    else:
                        muted.append({"key": k, "level": ack["level"], "since": ack.get("at"), "value": v,
                                      "message": HEALTH_TEXT.get(k) or ack.get("message") or metric_name(k)})
                elif LEVELS[level] <= LEVELS[ack["level"]] and not set(ALERT_PARTS.get(k) or []) - set(ack.get("parts") or ALERT_PARTS.get(k) or []):
                    self.clear_since.pop(k, None)
                    if (not ack.get("message") and HEALTH_TEXT.get(k)) or ("parts" not in ack and k in ALERT_PARTS):
                        # Remember what was muted, so the list reads well while the
                        # reading is missing and a new failed service still alerts.
                        ack.setdefault("message", "")
                        ack["message"] = ack["message"] or HEALTH_TEXT.get(k) or ""
                        if k in ALERT_PARTS:
                            ack.setdefault("parts", ALERT_PARTS[k])
                        named.append(k)
                    muted.append({"key": k, "level": level, "since": ack.get("at"), "value": v,
                                  "message": HEALTH_TEXT.get(k) or ack.get("message") or metric_name(k)})
                    level = None          # known and accepted: stay quiet
                    if st and st.get("level"):
                        events.append(dict(st["alert"], event="cleared", value=v, ended=now, muted=True))
                    st = None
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
            msg = HEALTH_TEXT.get(k) or "%s %s%s (%s %s)" % (
                metric_name(k), fmt_value(k, v), " full" if k.startswith("disk:") else "",
                "limit" if level == "warn" else "critical", fmt_value(k, lim) if lim is not None else "?")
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
        for k, ack in list(self.acks.items()):
            if k in seen:
                continue
            # The reading is missing. Usually for a moment (a viewer that just
            # started, a slow check): keep the mute and keep listing it. Only a
            # reading gone for days (UPS removed for good) drops it.
            if now - self.clear_since.setdefault(k, now) >= MUTE_GONE_DROP:
                unmute.append(k)
            else:
                muted.append({"key": k, "level": ack["level"], "since": ack.get("at"), "value": None,
                              "message": HEALTH_TEXT.get(k) or ack.get("message") or metric_name(k)})
        for k in list(self.clear_since):
            if k not in self.acks:
                self.clear_since.pop(k, None)
        if unmute or named:
            for k in unmute:
                self.acks.pop(k, None)
                self.clear_since.pop(k, None)
            try:
                fresh = load_acks(self.acks_path)
                for k in unmute:
                    fresh.pop(k, None)
                for k in named:
                    if k in fresh:
                        fresh[k]["message"] = fresh[k].get("message") or self.acks[k]["message"]
                        if "parts" in self.acks[k]:
                            fresh[k].setdefault("parts", self.acks[k]["parts"])
                save_acks(self.acks_path, fresh)
                self.acks_mtime = os.path.getmtime(self.acks_path)
            except OSError:
                pass
        self.muted = sorted(muted, key=lambda a: a["key"])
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


# ---------------------------------------------------------------- Discord
# Alerts can also go to a Discord channel through a webhook, so they reach a
# phone even when the Windows PC is off. The recorder service sends them; the
# webhook address is kept only in ~/serverperf/discord.json (mode 600).

DISCORD_FILE = os.path.expanduser("~/serverperf/discord.json")
DISCORD_RE = re.compile(r"^https://(?:(?:ptb|canary)\.)?discord(?:app)?\.com/api/webhooks/\d+/[A-Za-z0-9_.-]+$")
DISCORD_CATEGORIES = [
    ("disk", "Disk full"),
    ("temps", "High temperatures (CPU, GPU, drives, sensors)"),
    ("backup", "Failed backup"),
    ("raid", "RAID or drive problem"),
    ("offline", "Server offline, shutting down or restarted"),
    ("power", "Power: UPS on battery or low, a power supply lost power"),
    ("logins", "SSH logins: a login from a new address, or a burst of failed logins"),
    ("other", "Everything else (CPU, memory, failed services, updates, iDRAC sensors)"),
]
DISCORD_DEFAULTS = {"webhook": "", "categories": {"disk": True, "temps": True, "backup": True, "raid": True,
                                                  "offline": True, "power": True, "logins": True,
                                                  "other": False},
                    "cleared": True, "mention_crit": False}
DISCORD_UA = "ServerPerf (https://github.com/Fultzy/SSHStats_Local, 1.0)"


def discord_category(key):
    if key.startswith("disk:"):
        return "disk"
    if key == "cpu_temp" or key.startswith("temp:") or key.startswith("drive_temp:") or \
            (key.startswith("gpu") and key.endswith("_temp")):
        return "temps"
    if key == "backup_failed":
        return "backup"
    if key.startswith("ups_") or key.startswith("psu"):
        return "power"
    if key.startswith("ssh_"):
        return "logins"
    if key.split(":")[0] in ("raid", "drive", "drive_err", "raid_ctrl", "raid_battery", "health_age"):
        return "raid"
    return "other"


def load_discord(path=DISCORD_FILE):
    cfg = json.loads(json.dumps(DISCORD_DEFAULTS))
    try:
        with open(path) as f:
            data = json.load(f)
    except (OSError, ValueError):
        return cfg
    if isinstance(data, dict):
        if isinstance(data.get("webhook"), str):
            cfg["webhook"] = data["webhook"].strip()
        if isinstance(data.get("categories"), dict):
            for k, v in data["categories"].items():
                if k in cfg["categories"] and isinstance(v, bool):
                    cfg["categories"][k] = v
        for k in ("cleared", "mention_crit"):
            if isinstance(data.get(k), bool):
                cfg[k] = data[k]
    return cfg


def discord_config(path=DISCORD_FILE):
    cfg = load_discord(path)
    cfg["labels"] = [{"id": k, "label": v} for k, v in DISCORD_CATEGORIES]
    cfg["host"] = socket.gethostname()
    return cfg


def set_discord_config(b64, path=DISCORD_FILE):
    import base64
    data = json.loads(base64.b64decode(b64).decode("utf-8"))
    if not isinstance(data, dict):
        raise ValueError("settings must be an object")
    hook = (data.get("webhook") or "").strip()
    if hook and not DISCORD_RE.match(hook):
        raise ValueError("that doesn't look like a Discord webhook address (https://discord.com/api/webhooks/...)")
    cfg = load_discord(os.devnull)
    cfg["webhook"] = hook
    for k, v in (data.get("categories") or {}).items():
        if k in cfg["categories"] and isinstance(v, bool):
            cfg["categories"][k] = v
    for k in ("cleared", "mention_crit"):
        if isinstance(data.get(k), bool):
            cfg[k] = data[k]
    d = os.path.dirname(path)
    if d:
        os.makedirs(d, exist_ok=True)
    tmp = path + ".tmp"
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w") as f:
        json.dump(cfg, f, indent=2)
    os.chmod(tmp, 0o600)
    os.replace(tmp, path)
    return discord_config(path)


def discord_post(url, content, mention=False, timeout=10):
    """Post one message. Returns (ok, message)."""
    import urllib.request
    import urllib.error
    if not DISCORD_RE.match(url or ""):
        return False, "no Discord webhook set"
    if len(content) > 1990:
        content = content[:1980] + " ..."
    body = json.dumps({"content": content, "username": "ServerPerf",
                       "allowed_mentions": {"parse": ["everyone"] if mention else []}}).encode("utf-8")
    for attempt in range(3):
        req = urllib.request.Request(url, data=body, method="POST",
                                     headers={"Content-Type": "application/json", "User-Agent": DISCORD_UA})
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                resp.read()
            return True, "sent"
        except urllib.error.HTTPError as e:
            text = e.read().decode("utf-8", "replace")[:300]
            if e.code == 429 and attempt < 2:
                try:
                    wait = float(json.loads(text).get("retry_after", 2))
                except (ValueError, AttributeError):
                    wait = 2.0
                time.sleep(min(30.0, max(0.5, wait)))
                continue
            if e.code in (401, 404):
                return False, "Discord says the webhook doesn't exist (deleted, or the address was copied wrong)"
            return False, "Discord answered %d: %s" % (e.code, text)
        except (urllib.error.URLError, OSError) as e:
            return False, "could not reach Discord: %s" % getattr(e, "reason", e)
    return False, "Discord kept asking to slow down"


def ago(seconds):
    m = int(seconds // 60)
    if m < 60:
        return "%d min" % max(1, m)
    h, m = divmod(m, 60)
    if h < 48:
        return "%dh %02dm" % (h, m)
    return "%d days" % (h // 24)


def discord_test(path=DISCORD_FILE):
    cfg = load_discord(path)
    if not cfg["webhook"]:
        return {"ok": False, "message": "No webhook saved yet"}
    on = [label for k, label in DISCORD_CATEGORIES if cfg["categories"].get(k)]
    ok, msg = discord_post(cfg["webhook"], "\U0001F9EA **%s**: test from ServerPerf. Discord alerts work.\nYou'll get: %s." % (
        socket.gethostname(), "; ".join(on) if on else "nothing (every alert type is off)"))
    return {"ok": ok, "message": "Test message sent" if ok else msg}


class DiscordNotifier:
    """Sends alert events from the recorder to Discord on a worker thread, so a
    slow or unreachable Discord never holds up the readings."""

    def __init__(self, path=DISCORD_FILE, quiet=None):
        self.path = path
        self.mtime = -1
        self.cfg = load_discord(os.devnull)
        self.host = socket.gethostname()
        # Alerts that were open when the recorder last stopped: their first
        # "started" again is not news, so it isn't sent a second time.
        self.quiet = dict(quiet or {})
        self.quiet_until = time.time() + 3600
        self.q = []
        self.cv = threading.Condition()
        threading.Thread(target=self.worker, daemon=True).start()

    def reload(self):
        try:
            m = os.path.getmtime(self.path)
        except OSError:
            m = None
        if m != self.mtime:
            self.mtime = m
            self.cfg = load_discord(self.path)

    def wants(self, cat):
        self.reload()
        return bool(self.cfg["webhook"]) and self.cfg["categories"].get(cat, False)

    def send(self, content, mention=False):
        with self.cv:
            if len(self.q) < 50:
                self.q.append((content, mention))
            self.cv.notify()

    def worker(self):
        while True:
            with self.cv:
                while not self.q:
                    self.cv.wait()
                content, mention = self.q.pop(0)
            ok, msg = discord_post(self.cfg["webhook"], content, mention)
            if not ok:
                sys.stderr.write("serverstat: Discord: %s\n" % msg)
            time.sleep(1.0)   # stay well under Discord's rate limit

    def alert_events(self, events):
        lines, mention = [], False
        quiet = self.quiet if time.time() < self.quiet_until else {}
        for e in events:
            cat = discord_category(e["key"])
            if not self.wants(cat):
                continue
            if e["event"] == "started" and quiet.get(e["key"]) == e["level"]:
                quiet.pop(e["key"], None)
                continue
            quiet.pop(e["key"], None)
            msg = e.get("message") or e["key"]
            if e["event"] == "cleared":
                if e["key"].startswith("ssh_new:"):
                    continue   # the hour is up, nothing went back to normal
                if self.cfg.get("cleared") and not e.get("muted"):
                    if e["key"] == "ssh_failed":
                        lines.append("✅ Failed SSH logins have calmed down")
                    elif e["key"].startswith("ups_on_battery:"):
                        lines.append("✅ Power is back: UPS %s is on mains power again" % e["key"].split(":", 1)[1])
                    else:
                        lines.append("✅ Back to normal: %s" % msg)
            elif e["key"].startswith("ssh_") and e["level"] == "warn":
                lines.append("%s %s" % ("\U0001F511" if e["key"].startswith("ssh_new:") else "\U0001F6AB", msg))
            elif e["level"] == "crit":
                lines.append("\U0001F534 **CRITICAL**: %s" % msg)
                mention = mention or self.cfg.get("mention_crit", False)
            else:
                lines.append("\U0001F7E1 Warning: %s" % msg if e["event"] == "started" else "\U0001F7E1 Down to a warning: %s" % msg)
        if lines:
            self.send("%s**%s**\n%s" % ("@everyone " if mention else "", self.host, "\n".join(lines)), mention)

    def started(self, last_sample):
        """At recorder start: say so if the server has just booted after being away."""
        if not self.wants("offline"):
            return
        up = uptime_seconds() or 0
        if up > 900:
            return   # only the recorder restarted (an update), not the server
        boot = int(time.time() - up)
        text = "\U0001F7E2 **%s** is back up (started <t:%d:t>)." % (self.host, boot)
        if last_sample:
            text += " Its last reading before that was <t:%d:t>, %s earlier." % (last_sample, ago(boot - last_sample))
        self.send(text)

    def stopping(self):
        """At recorder stop: tell Discord if the whole server is going down.
        Sent straight away, since the network goes soon after."""
        try:
            state = subprocess.run(["systemctl", "is-system-running"], capture_output=True, text=True, timeout=5).stdout.strip()
        except (OSError, subprocess.SubprocessError):
            return
        if state != "stopping" or not self.wants("offline"):
            return
        reboot = False
        try:
            jobs = subprocess.run(["systemctl", "list-jobs", "--no-legend"], capture_output=True, text=True, timeout=5).stdout
            reboot = "reboot.target" in jobs
        except (OSError, subprocess.SubprocessError):
            pass
        discord_post(self.cfg["webhook"], "\U0001F53B **%s** is %s (<t:%d:t>)." % (
            self.host, "restarting" if reboot else "shutting down", int(time.time())), timeout=5)


# ---------------------------------------------------------------- weekly health report
# Once a week the recorder posts a summary to the same Discord webhook as the
# alerts: disk growth, RAID and drive (SMART) trends, the hottest readings,
# updates waiting and uptime. The day, time and time zone are kept in
# ~/serverperf/weekly.json; what the last report saw of each drive is kept in
# ~/serverperf/weekly-state.json, so the next one can say what changed.

WEEKLY_FILE = os.path.expanduser("~/serverperf/weekly.json")
WEEKLY_STATE = os.path.expanduser("~/serverperf/weekly-state.json")
WEEKLY_DAYS = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"]   # Python's weekday() order
WEEKLY_DEFAULTS = {"enabled": True, "day": "mon", "time": "08:00", "tz": "America/Chicago"}
WEEKLY_ZONES = [("", "Server's own clock"), ("America/New_York", "US Eastern"), ("America/Chicago", "US Central"),
                ("America/Denver", "US Mountain"), ("America/Phoenix", "Arizona"), ("America/Los_Angeles", "US Pacific"),
                ("America/Anchorage", "Alaska"), ("Pacific/Honolulu", "Hawaii"), ("UTC", "UTC"),
                ("Europe/London", "UK"), ("Europe/Berlin", "Central Europe")]
WEEKLY_TIME_RE = re.compile(r"^([01]\d|2[0-3]):([0-5]\d)$")
WEEKLY_LATE = 12 * 3600   # a report missed by more than this (server off) waits for next week


def _zone(name):
    """A tzinfo for an IANA zone name, or None for the server's own clock (or no zoneinfo, Python < 3.9)."""
    if not name:
        return None
    try:
        from zoneinfo import ZoneInfo
        return ZoneInfo(name)
    except Exception:
        return None


def load_weekly(path=WEEKLY_FILE):
    cfg = dict(WEEKLY_DEFAULTS)
    try:
        with open(path) as f:
            data = json.load(f)
    except (OSError, ValueError):
        return cfg
    if isinstance(data, dict):
        if isinstance(data.get("enabled"), bool):
            cfg["enabled"] = data["enabled"]
        if data.get("day") in WEEKLY_DAYS:
            cfg["day"] = data["day"]
        if isinstance(data.get("time"), str) and WEEKLY_TIME_RE.match(data["time"]):
            cfg["time"] = data["time"]
        if isinstance(data.get("tz"), str) and (data["tz"] == "" or _zone(data["tz"])):
            cfg["tz"] = data["tz"]
    return cfg


def weekly_due(cfg, now, step=0):
    """The last scheduled time at or before now (step 0), or the next one after it (step 1), as epoch seconds."""
    import datetime
    z = _zone(cfg["tz"])
    hh, mm = (int(x) for x in cfg["time"].split(":"))
    here = datetime.datetime.fromtimestamp(now, z) if z else datetime.datetime.fromtimestamp(now)
    d = here.date() - datetime.timedelta(days=(here.weekday() - WEEKLY_DAYS.index(cfg["day"])) % 7)
    for _ in range(3):
        t = datetime.datetime(d.year, d.month, d.day, hh, mm, tzinfo=z).timestamp()
        if t <= now:
            break
        d -= datetime.timedelta(days=7)
    if step:
        d += datetime.timedelta(days=7)
        t = datetime.datetime(d.year, d.month, d.day, hh, mm, tzinfo=z).timestamp()
    return int(t)


def _read_json(path, default):
    try:
        with open(path) as f:
            v = json.load(f)
        return v if isinstance(v, type(default)) else default
    except (OSError, ValueError):
        return default


def _write_json(path, data, mode=0o600):
    d = os.path.dirname(path)
    if d:
        os.makedirs(d, exist_ok=True)
    tmp = path + ".tmp"
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, mode)
    with os.fdopen(fd, "w") as f:
        json.dump(data, f, indent=2)
    os.replace(tmp, path)


def weekly_config(path=WEEKLY_FILE, state=WEEKLY_STATE):
    cfg = load_weekly(path)
    now = time.time()
    cfg["next"] = weekly_due(cfg, now, 1)
    cfg["last_sent"] = _read_json(state, {}).get("last_sent")
    cfg["zones"] = [{"id": k, "label": v} for k, v in WEEKLY_ZONES]
    cfg["zoneinfo"] = _zone("UTC") is not None
    cfg["webhook_set"] = bool(load_discord()["webhook"])
    return cfg


def set_weekly_config(b64, path=WEEKLY_FILE):
    import base64
    data = json.loads(base64.b64decode(b64).decode("utf-8"))
    if not isinstance(data, dict):
        raise ValueError("settings must be an object")
    cfg = dict(WEEKLY_DEFAULTS)
    if "enabled" in data:
        cfg["enabled"] = bool(data["enabled"])
    if data.get("day") is not None:
        if data["day"] not in WEEKLY_DAYS:
            raise ValueError("day must be one of %s" % ", ".join(WEEKLY_DAYS))
        cfg["day"] = data["day"]
    if data.get("time") is not None:
        if not WEEKLY_TIME_RE.match(str(data["time"])):
            raise ValueError("time must look like 08:00")
        cfg["time"] = data["time"]
    if data.get("tz") is not None:
        if data["tz"] and not _zone(data["tz"]):
            raise ValueError("unknown time zone %r (or this server's Python has no zoneinfo)" % data["tz"])
        cfg["tz"] = data["tz"]
    _write_json(path, cfg, 0o644)
    return weekly_config(path)


def _week_rows(db, frm):
    """Five-minute rollup rows since frm: [(t, {key: [avg, min, max]})]."""
    return [(t, json.loads(data)) for t, data in db.execute("SELECT t, data FROM rollup WHERE t >= ? ORDER BY t", (frm,))]


def _peak(rows, key):
    """(max, when, average) of one key over the rows, or None."""
    best, when, total, n = None, None, 0.0, 0
    for t, d in rows:
        v = d.get(key)
        if not v:
            continue
        total += v[0]
        n += 1
        if best is None or v[2] > best:
            best, when = v[2], t
    return (best, when, total / n) if n else None


def _when(t):
    return "<t:%d:f>" % t


def _plural(n, word):
    return "%d %s%s" % (n, word, "" if n == 1 else "s")


def _drive_counters(d):
    """The counters of one drive that should never go up."""
    return {k: d.get(k) for k in ("media_errors", "other_errors", "predictive_failures", "reallocated",
                                  "pending", "uncorrectable", "wear_percent") if d.get(k) is not None}


DRIVE_COUNTER_WORDS = {"media_errors": "media errors", "other_errors": "other errors",
                       "predictive_failures": "failure predictions", "reallocated": "reallocated sectors",
                       "pending": "pending sectors", "uncorrectable": "uncorrectable sectors", "wear_percent": "% worn"}


def weekly_report(db, now=None, prev_drives=None, health=None, uptime=None):
    """Build the report. Returns (lines, drives) where drives is what to remember
    for the next report's comparison."""
    now = int(now or time.time())
    frm = now - 7 * 86400
    host = socket.gethostname()
    rows = _week_rows(db, frm)
    latest = db.execute("SELECT t, data FROM samples ORDER BY t DESC LIMIT 1").fetchone()
    cur = json.loads(latest[1]) if latest else {}
    if not cur and rows:
        cur = {k: v[0] for k, v in rows[-1][1].items()}
    attention = []
    out = []

    # Readings missing (server off or recorder stopped) and uptime.
    up = uptime if uptime is not None else uptime_seconds()
    gap, prev_t = 0, None
    for t, _ in rows:
        if prev_t is not None and t - prev_t > 900:
            gap += t - prev_t - ROLLUP
        prev_t = t
    covered = (rows[-1][0] - rows[0][0] + ROLLUP) if rows else 0
    line = "⏱ Up %s" % ago(up) if up else "⏱ Uptime unknown"
    if rows and rows[0][0] - frm > 3600:
        line += ". History only covers the last %s" % ago(covered)
    if gap > 0:
        line += ". No readings for %s this week (server off or recorder stopped)" % ago(gap)
    out.append(line + ".")

    # Alerts this week.
    alerts = []
    try:
        alerts = db.execute("SELECT key, level, message, started, ended FROM alerts WHERE started >= ? OR ended IS NULL"
                            " OR ended >= ? ORDER BY started", (frm, frm)).fetchall()
    except sqlite3.Error:
        pass
    open_now = [a for a in alerts if a[4] is None]
    crit = sum(1 for a in alerts if a[1] == "crit")
    if alerts:
        line = "\U0001F6A8 %s this week" % _plural(len(alerts), "alert")
        if crit:
            line += " (%d critical)" % crit
        line += ", %d still open" % len(open_now) if open_now else ", all cleared"
        out.append(line + ":")
        seen = {}
        for key, level, msg, a, b in alerts:
            seen.setdefault(msg, [level, a, b, 0])[3] += 1
        for msg, (level, a, b, n) in list(seen.items())[:6]:
            out.append("  • %s %s%s, %s" % ("\U0001F534" if level == "crit" else "\U0001F7E1", msg,
                                                 " (%d times)" % n if n > 1 else "",
                                                 "since " + _when(a) if b is None else "%s, lasted %s" % (_when(a), ago(max(60, b - a)))))
        if len(seen) > 6:
            out.append("  • and %d more" % (len(seen) - 6))
        if open_now:
            attention.append(_plural(len(open_now), "open alert"))
    else:
        out.append("\U0001F6A8 No alerts this week.")

    # Disk space and how fast it's growing.
    disk_lines = []
    for k in sorted(cur):
        if not k.startswith("disk:"):
            continue
        mount = k[5:]
        if mount in ("/boot/efi", "/efi", "/boot/firmware"):
            continue
        used_pct, free = cur.get(k), cur.get("disk_free:" + mount)
        if used_pct is None or free is None:
            continue
        first = next(((t, d["disk_free:" + mount][0]) for t, d in rows if "disk_free:" + mount in d), None)
        line = "  • `%s` %.0f%% used, %s free" % (mount, used_pct, human(free))
        if first and (latest[0] if latest else now) - first[0] >= 86400:
            span = (latest[0] if latest else now) - first[0]
            grew = first[1] - free
            if abs(grew) >= 1e6:
                line += ", %s%s this week" % ("+" if grew > 0 else "-", human(abs(grew) * 7 * 86400 / span))
            else:
                line += ", no change this week"
            if grew > 1e6:
                weeks = free / (grew * 7 * 86400 / span)
                if weeks < 104:
                    line += ", full in about %s" % (_plural(int(weeks), "week") if weeks >= 2 else _plural(max(1, int(weeks * 7)), "day"))
                    if weeks < 8:
                        attention.append("`%s` fills up in %s" % (mount, _plural(max(1, int(weeks * 7)), "day")))
        if used_pct >= 90:
            attention.append("`%s` is %.0f%% full" % (mount, used_pct))
        disk_lines.append(line)
    if disk_lines:
        out.append("\U0001F4BE **Disk space**")
        out.extend(disk_lines)

    # RAID controller, volumes and each drive (SMART), with what changed since the last report.
    h = health if health is not None else read_health()
    drives_now = {}
    if h and (h.get("controllers") or h.get("drives")):
        out.append("\U0001F5C4 **RAID and drives**")
        for c in h.get("controllers") or []:
            line = "  • %s: %s" % (c.get("model"), c.get("status"))
            b = c.get("battery")
            if b:
                line += ", cache battery %s" % (b.get("state") or "?").lower()
            out.append(line)
            if c.get("ok") or (b and b.get("ok")):
                attention.append("RAID controller")
        for v in h.get("volumes") or []:
            out.append("  • Volume %s (%s, %s): %s" % (v.get("name") or v["id"], v.get("raid"), v.get("size"), v.get("state")))
            if v.get("ok"):
                attention.append("RAID volume %s is %s" % (v.get("name") or v["id"], (v.get("state") or "?").lower()))
        prev_drives = prev_drives or {}
        for d in h.get("drives") or []:
            slot = d["slot"]
            key = norm_serial(d.get("serial")) or slot
            counters = _drive_counters(d)
            drives_now[key] = counters
            pk = _peak(rows, "drive_temp:" + slot)
            icon = {0: "✅", 1: "\U0001F7E1"}.get(d.get("ok", 0), "\U0001F534")
            bits = []
            if d.get("temp_c") is not None:
                bits.append("%s°C%s" % (d["temp_c"], " (peak %.0f°C)" % pk[0] if pk and pk[0] > d["temp_c"] else ""))
            before = prev_drives.get(key)
            changed = []
            for ck, v in counters.items():
                was = (before or {}).get(ck)
                if before is not None and was is not None and v > was and ck != "wear_percent":
                    changed.append("%s %d → %d" % (DRIVE_COUNTER_WORDS[ck], was, v))
            if changed:
                if icon == "\u2705":
                    icon = "\U0001F7E1"
                bits.append("**up since last week: %s**" % ", ".join(changed))
                attention.append("drive %s errors went up" % slot)
            else:
                bad = ["%d %s" % (v, DRIVE_COUNTER_WORDS[ck]) for ck, v in counters.items() if v and ck != "wear_percent"]
                bits.append(", ".join(bad) if bad else "no errors")
            if counters.get("wear_percent") is not None:
                bits.append("%d%% worn" % counters["wear_percent"])
            if d.get("power_on_hours"):
                bits.append("%.1f years on" % (d["power_on_hours"] / 8766.0))
            if d.get("problems"):
                bits.append(", ".join(d["problems"]))
            if d.get("ok") and not changed:
                attention.append("drive %s %s" % (slot, (d.get("state") or "needs attention").lower()))
            out.append("  %s %s %s: %s" % (icon, slot, d.get("model") or "?", "; ".join(bits)))
        if h.get("age_seconds") and h["age_seconds"] > 3 * 3600:
            out.append("  (the drive check last ran %s ago)" % ago(h["age_seconds"]))

    # Hottest readings.
    temp_lines = []
    for k, name in [("cpu_temp", "CPU")] + [(k, metric_name(k).replace(" temperature", ""))
                                             for k in sorted(cur) if k.startswith("gpu") and k.endswith("_temp")]:
        pk = _peak(rows, k)
        if pk:
            temp_lines.append("  • %s peak %.0f°C at %s (average %.0f°C)" % (name, pk[0], _when(pk[1]), pk[2]))
    others = []
    for k in {k for _, d in rows for k in d if k.startswith("temp:") or k.startswith("ipmi_temp:")}:
        pk = _peak(rows, k)
        if pk:
            others.append((pk[0], pk[1], metric_name(k).replace(" temperature", "")))
    for v, t, name in sorted(others, reverse=True)[:3]:
        temp_lines.append("  • %s peak %.0f°C at %s" % (name, v, _when(t)))
    if temp_lines:
        out.append("\U0001F321 **Hottest this week**")
        out.extend(temp_lines)

    # How busy it was.
    busy = []
    for k, name in (("cpu", "CPU"), ("mem", "Memory")):
        pk = _peak(rows, k)
        if pk:
            busy.append("%s average %.0f%%, peak %.0f%%" % (name, pk[2], pk[0]))
    if busy:
        out.append("\U0001F4C8 " + "; ".join(busy) + ".")
    if cur.get("inst_running") is not None:
        out.append("\U0001F5A5 %s running now." % _plural(int(cur["inst_running"]), "VM or container").replace("VM or containers", "VMs and containers"))

    # Updates waiting.
    if cur.get("updates") is not None:
        n, sec = int(cur["updates"]), int(cur.get("security_updates") or 0)
        if n:
            line = "\U0001F4E6 %s waiting" % _plural(n, "update")
            if sec:
                line += " (%d security)" % sec
                attention.append(_plural(sec, "security update"))
        else:
            line = "\U0001F4E6 Packages are up to date"
        if cur.get("reboot_required"):
            line += ". A restart is needed to finish earlier updates"
        out.append(line + ".")

    head = "\U0001F4CB **%s weekly health report** (%s to %s)" % (host, "<t:%d:d>" % frm, "<t:%d:d>" % now)
    verdict = ("⚠ **Needs a look:** " + "; ".join(dict.fromkeys(attention))) if attention else "✅ **All healthy.**"
    return [head, verdict] + out, drives_now


def weekly_chunks(lines, limit=1900):
    """Split report lines into Discord-sized messages."""
    msgs, cur = [], ""
    for line in lines:
        if cur and len(cur) + len(line) + 1 > limit:
            msgs.append(cur)
            cur = ""
        cur = (cur + "\n" + line) if cur else line[:limit]
    if cur:
        msgs.append(cur)
    return msgs


def weekly_preview(db_path, send=False, state=WEEKLY_STATE):
    db = open_db(db_path)
    if db is None:
        return {"ok": False, "message": "no history yet: the recorder is not installed or has not run"}
    lines, _ = weekly_report(db, prev_drives=_read_json(state, {}).get("drives"))
    db.close()
    if not send:
        return {"ok": True, "text": "\n".join(lines)}
    hook = load_discord()["webhook"]
    if not hook:
        return {"ok": False, "message": "No Discord webhook saved yet"}
    for m in weekly_chunks(lines):
        ok, msg = discord_post(hook, m)
        if not ok:
            return {"ok": False, "message": msg}
        time.sleep(1.0)
    return {"ok": True, "message": "Report sent"}


class WeeklyReporter:
    """Checked from the recorder loop once a minute; sends the report when it's due."""

    def __init__(self, discord, path=WEEKLY_FILE, state=WEEKLY_STATE):
        self.discord, self.path, self.state = discord, path, state
        self.checked = 0

    def tick(self, db, now):
        if now - self.checked < 60:
            return
        self.checked = now
        cfg = load_weekly(self.path)
        if not cfg["enabled"]:
            return
        self.discord.reload()
        if not self.discord.cfg["webhook"]:
            return
        st = _read_json(self.state, {})
        due = weekly_due(cfg, now)
        if not st.get("last_sent"):
            # First run: start with the next scheduled time, not one already past.
            st["last_sent"] = int(now)
            self.save(st)
            return
        if st["last_sent"] >= due or now - due > WEEKLY_LATE:
            return
        try:
            lines, drives = weekly_report(db, now, st.get("drives"))
        except Exception as e:  # never stop the readings
            sys.stderr.write("serverstat: weekly report: %s\n" % e)
            lines, drives = None, st.get("drives")
        st.update(last_sent=int(now), drives=drives)
        self.save(st)
        for m in weekly_chunks(lines or []):
            self.discord.send(m)

    def save(self, st):
        try:
            _write_json(self.state, st)
        except OSError as e:
            sys.stderr.write("serverstat: weekly report state: %s\n" % e)


# How sizes and clock times are written (Discord alerts, alert messages, --text, the web page).
# The desktop app's Settings page saves this on every server; edit by hand with --set-display.
DISPLAY_FILE = os.path.expanduser("~/serverperf/display.json")
UNIT_SYSTEMS = {
    # name: (step, labels)
    "windows": (1024.0, ("B", "KB", "MB", "GB", "TB", "PB")),     # 1024 steps, KB/MB/GB labels, like Windows Explorer
    "binary": (1024.0, ("B", "KiB", "MiB", "GiB", "TiB", "PiB")),  # 1024 steps, IEC labels, like Linux tools
    "decimal": (1000.0, ("B", "KB", "MB", "GB", "TB", "PB")),      # 1000 steps, like drive makers and macOS
}
DISPLAY_DEFAULTS = {"units": "windows", "clock": "24"}
_display_cache = [None, dict(DISPLAY_DEFAULTS)]


def load_display(path=None):
    """{"units": windows|binary|decimal, "clock": "12"|"24"}; re-read only when the file changes."""
    path = path or DISPLAY_FILE
    try:
        mt = os.stat(path).st_mtime
    except OSError:
        mt = None
    if mt != _display_cache[0]:
        d = dict(DISPLAY_DEFAULTS)
        if mt is not None:
            try:
                with open(path) as f:
                    got = json.load(f)
                if isinstance(got, dict):
                    if got.get("units") in UNIT_SYSTEMS:
                        d["units"] = got["units"]
                    if str(got.get("clock")) in ("12", "24"):
                        d["clock"] = str(got["clock"])
            except (OSError, ValueError):
                pass
        _display_cache[0], _display_cache[1] = mt, d
    return dict(_display_cache[1])


def set_display(units=None, clock=None, path=None):
    path = path or DISPLAY_FILE
    d = load_display(path)
    if units is not None:
        if units not in UNIT_SYSTEMS:
            raise ValueError("units must be one of %s" % ", ".join(sorted(UNIT_SYSTEMS)))
        d["units"] = units
    if clock is not None:
        if str(clock) not in ("12", "24"):
            raise ValueError("clock must be 12 or 24")
        d["clock"] = str(clock)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = path + ".tmp"
    with open(tmp, "w") as f:
        json.dump(d, f, indent=2)
    os.replace(tmp, path)
    return load_display(path)


def human(n):
    if n is None:
        return "?"
    step, labels = UNIT_SYSTEMS[load_display()["units"]]
    for unit in labels:
        if abs(n) < step or unit == labels[-1]:
            return ("%.1f %s" % (n, unit)) if unit != "B" else "%d %s" % (n, unit)
        n /= step


def clock(t=None, seconds=False, date=False):
    """Local clock time in the chosen 12/24-hour style, e.g. 14:05 or 2:05 PM."""
    lt = time.localtime(time.time() if t is None else t)
    if load_display()["clock"] == "12":
        s = time.strftime("%I:%M" + (":%S" if seconds else "") + " %p", lt).lstrip("0")
    else:
        s = time.strftime("%H:%M" + (":%S" if seconds else ""), lt)
    return (time.strftime("%Y-%m-%d ", lt) + s) if date else s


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
    for a in (r.get("ai") or {}).get("servers", []):
        lines.append("AI   %s: %s" % (a["name"], a["error"] or ", ".join(m["name"] for m in a["models"]) or "no model loaded"))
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
    h = r.get("disk_health")
    if h:
        for c in h.get("controllers") or []:
            b = c.get("battery")
            lines.append("RAID %s  %s%s" % (c.get("model"), c.get("status"),
                                            "  battery %s" % b["state"] if b else ""))
        for v in h.get("volumes") or []:
            lines.append("VD   %-6s %-12s %-7s %-10s %s" % (v["id"], (v.get("name") or "")[:12], v.get("raid"), v.get("size"), v.get("state")))
        for d in h.get("drives") or []:
            lines.append("PD   %-10s %-24s %-10s %4s C  media err %s  %s" % (
                d["slot"], (d.get("model") or "?")[:24], d.get("state"),
                "?" if d.get("temp_c") is None else d["temp_c"],
                "?" if d.get("media_errors") is None else d["media_errors"], ", ".join(d.get("problems") or [])))
        for e in h.get("errors") or []:
            lines.append("HLTH " + e)
    ip = r.get("ipmi")
    if ip:
        lines.append("IPMI power %s W  fans %s  %s" % (
            "?" if ip.get("power_watts") is None else "%.0f" % ip["power_watts"],
            " ".join("%s:%d" % (f["name"], f["rpm"]) for f in ip.get("fans") or []),
            "  ".join("%s %.0f C" % (t["name"], t["celsius"]) for t in ip.get("temps") or [])))
        for e in ip.get("errors") or []:
            lines.append("IPMI " + e)
    for p in (ip or {}).get("psus") or []:
        lines.append("PSU  %-6s %s" % (p["name"], p.get("text")))
    up = r.get("ups")
    if up:
        for u in up.get("units") or []:
            if u.get("lost"):
                lines.append("UPS  %s: %s" % (u["name"], u.get("error")))
                continue
            lines.append("UPS  %s (%s): %s  battery %s%%  %s left  load %s%%%s" % (
                u["name"], u.get("model"), u.get("status_text") or "?",
                "?" if u.get("charge_percent") is None else "%.0f" % u["charge_percent"], _mins(u.get("runtime_seconds")),
                "?" if u.get("load_percent") is None else "%.0f" % u["load_percent"],
                "" if u.get("power_watts") is None else "  %.0f W" % u["power_watts"]))
        if not up.get("units"):
            lines.append("UPS  none found" + (": " + "; ".join(up.get("errors")) if up.get("errors") else ""))
    sy = r.get("system")
    if sy:
        lines.append("SYS  %d failed services  %s updates (%s security)%s" % (
            len(sy.get("failed_units") or []), sy.get("updates", "?"), sy.get("security_updates", "?"),
            "  RESTART NEEDED" if sy.get("reboot_required") else ""))
        for u in sy.get("failed_units") or []:
            lines.append("FAIL %s  %s" % (u["unit"], u.get("description", "")))
    for s in t["sensors"]:
        lines.append("TEMP %-12s %-16s %5.1f C" % (s["chip"], s["label"], s["celsius"]))
    return "\n".join(lines)



# ---- file browser (for the desktop app's Files tab). Everything runs as the logged-in user,
# so folders only root can read show as root-only, and writes only work where you may write.
# Requests come as one JSON line on stdin, so odd file names never pass through a shell.

def _entry(path, name):
    full = os.path.join(path, name)
    try:
        st = os.lstat(full)
    except OSError:
        return None
    import stat as _s
    link = _s.S_ISLNK(st.st_mode)
    target, is_dir = None, _s.S_ISDIR(st.st_mode)
    if link:
        try:
            target = os.readlink(full)
            is_dir = os.path.isdir(full)
        except OSError:
            pass
    try:
        import pwd
        owner = pwd.getpwuid(st.st_uid).pw_name
    except (KeyError, ImportError):
        owner = str(st.st_uid)
    return {"name": name, "dir": is_dir, "link": target, "size": None if is_dir else st.st_size,
            "mtime": int(st.st_mtime), "mode": _s.filemode(st.st_mode), "owner": owner,
            "hidden": name.startswith("."), "writable": os.access(full, os.W_OK, follow_symlinks=False) if not link else os.access(path, os.W_OK)}


def _whoami():
    try:
        import pwd
        return pwd.getpwuid(os.getuid()).pw_name
    except (KeyError, ImportError):
        return ""


def _fs_path(p):
    if not isinstance(p, str) or not p.startswith("/") or "\0" in p:
        raise ValueError("bad path")
    return "/" + os.path.normpath(p).lstrip("/")   # normpath keeps a leading "//", which would slip past _fs_guard


def _fs_guard(p):
    """Paths the app will never delete, move or rename, whatever the permissions say."""
    home = os.path.expanduser("~")
    keep = {"/", home, "/home", "/root", "/etc", "/usr", "/var", "/boot", "/bin", "/sbin", "/lib", "/lib64",
            "/opt", "/srv", "/mnt", "/media", "/proc", "/sys", "/dev", "/run", "/tmp", "/snap"}
    if p in keep or p.count("/") < 2 and p not in ("/data", "/storage"):
        raise ValueError("%s is protected: the app won't delete, move or rename it" % p)
    for k in (os.path.join(home, ".ssh"), os.path.join(home, "serverperf")):
        if p == k:
            raise ValueError("%s is protected: the app won't delete, move or rename it" % p)


def _disk(path):
    try:
        v = os.statvfs(path)
        return {"total": v.f_blocks * v.f_frsize, "free": v.f_bavail * v.f_frsize}
    except OSError:
        return None


class _Stopped(Exception):
    """The app went away (cancelled or disconnected) in the middle of a move."""


def _tell(done, total, text):
    """One progress line for the app. False when nobody is listening any more."""
    try:
        sys.stdout.write(json.dumps({"line": text, "done": done, "total": total}, separators=(",", ":")) + "\n")
        sys.stdout.flush()
        return True
    except (OSError, ValueError):
        return False


def _tree_check(src):
    """(bytes of file data, bytes used on disk) under src; sparse files use less. Raises when src couldn't be removed again after copying it to
    another disk, so a move never ends with half of it in both places."""
    st = os.lstat(src)
    if not os.path.isdir(src) or os.path.islink(src):
        return st.st_size, min(st.st_size, st.st_blocks * 512)
    total = used = 0

    def fail(e):
        raise ValueError("%s: %s" % (e.filename, e.strerror))
    for root, dirs, files in os.walk(src, onerror=fail):
        if os.lstat(root).st_dev != st.st_dev:
            raise ValueError("%s is another disk mounted inside this folder" % root)
        if (dirs or files) and not os.access(root, os.W_OK | os.X_OK):
            raise ValueError("you can't remove things from %s" % root)
        for f in files:
            fs = os.lstat(os.path.join(root, f))
            total += fs.st_size
            used += min(fs.st_size, fs.st_blocks * 512)
    return total, used


def _tree_size(p):
    """Bytes copied so far. Things may vanish or be unreadable: they just don't count."""
    try:
        total = os.lstat(p).st_size if not os.path.isdir(p) or os.path.islink(p) else 0
    except OSError:
        return 0
    if os.path.isdir(p) and not os.path.islink(p):
        for root, _, files in os.walk(p):
            for f in files:
                try:
                    total += os.lstat(os.path.join(root, f)).st_size
                except OSError:
                    pass
    return total


def _remove_tree(p):
    if os.path.isdir(p) and not os.path.islink(p):
        shutil.rmtree(p)
    else:
        os.remove(p)


def _move_across(src, dst, size, before, total):
    """Move to another disk: copy under a temporary name, put it in place, then remove the original.
    The original is only touched once the whole copy is safely on the other disk."""
    tmp = os.path.join(os.path.dirname(dst), ".serverperf-move-%d-%d" % (os.getpid(), time.time()))
    name = os.path.basename(src)
    p = None
    try:
        with tempfile.TemporaryFile() as errf:
            # cp -a keeps times, permissions, links and sparse files (VM disks).
            p = subprocess.Popen(["cp", "-a", "-T", "--", src, tmp], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                 stderr=errf, env=dict(os.environ, LC_ALL="C.UTF-8"))
            wait = 0.5
            while True:
                try:
                    p.wait(wait)
                    break
                except subprocess.TimeoutExpired:
                    t0 = time.time()
                    done = min(size, _tree_size(tmp))
                    wait = max(1.0, 10 * (time.time() - t0))   # counting a huge tree mustn't slow the copy
                    if not _tell(before + done, total, name):
                        raise _Stopped()
            if p.returncode != 0:
                errf.seek(0)
                err = errf.read().decode("utf-8", "replace").replace(tmp, dst).strip().splitlines()
                raise OSError("couldn't copy it: " + ("; ".join(err[:3]) or "cp exit code %d" % p.returncode))
        subprocess.call(["sync", "-f", tmp], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        if not _tell(before + size, total, name):
            raise _Stopped()
        if os.path.lexists(dst):
            raise OSError("%s already exists" % dst)
        os.rename(tmp, dst)
    except BaseException:
        if p is not None and p.poll() is None:
            p.kill()
            p.wait()
        if os.path.lexists(tmp):
            try:
                _remove_tree(tmp)
            except OSError:
                pass
        raise
    try:
        _remove_tree(src)
    except OSError as e:
        raise OSError("it's now in %s, but the original couldn't be fully removed: %s" % (os.path.dirname(dst), e.strerror or e))


def files_move(req):
    """{"op": "move", "paths": [...], "to": DIR}. Never overwrites: if a name is taken in DIR nothing
    moves and the answer lists them in "clash". On one disk it's a rename; to another disk it copies
    first, with {"line", "done", "total"} progress lines."""
    dest = _fs_path(req.get("to"))
    paths = [_fs_path(p) for p in req.get("paths") or []]
    if not paths:
        return {"ok": False, "message": "nothing to move"}
    if not os.path.isdir(dest):
        return {"ok": False, "message": "%s isn't a folder (or doesn't exist)" % dest}
    if not os.access(dest, os.W_OK | os.X_OK):
        return {"ok": False, "message": "You can't write in %s." % dest}
    real = os.path.realpath(dest)
    clash = []
    for p in paths:
        _fs_guard(p)
        os.lstat(p)
        if os.path.realpath(os.path.dirname(p)) == real:
            return {"ok": False, "message": "%s is already in %s" % (os.path.basename(p), dest)}
        if os.path.isdir(p) and not os.path.islink(p) and (real + "/").startswith(os.path.realpath(p) + "/"):
            return {"ok": False, "message": "%s can't be moved into itself" % os.path.basename(p)}
        if os.path.lexists(os.path.join(dest, os.path.basename(p))):
            clash.append(os.path.basename(p))
    if clash:
        return {"ok": False, "clash": clash, "message": "Already in %s:\n%s" % (dest, "\n".join(clash[:12]))}

    moved, moved_bytes, errors, across = 0, 0, [], []
    for p in paths:
        dst = os.path.join(dest, os.path.basename(p))
        try:
            if os.path.lexists(dst):
                raise OSError("%s already exists" % dst)
            os.rename(p, dst)
            moved += 1
        except OSError as e:
            if e.errno == errno.EXDEV:
                across.append((p, dst))
            else:
                errors.append("%s: %s" % (os.path.basename(p), e.strerror or e))
    todo = []
    for p, dst in across:
        try:
            todo.append((p, dst) + _tree_check(p))
        except (OSError, ValueError) as e:
            errors.append("%s: %s" % (os.path.basename(p), getattr(e, "strerror", None) or e))
    total = sum(t[2] for t in todo)
    free = (_disk(dest) or {}).get("free")
    need = sum(t[3] for t in todo)
    if todo and free is not None and need > free:
        errors.append("Not enough space in %s: %s needed, %s free" % (dest, human(need), human(free)))
        todo = []
    before = 0
    for p, dst, size, _ in todo:
        try:
            _move_across(p, dst, size, before, total)
            moved += 1
            moved_bytes += size
        except _Stopped:
            return {"ok": False, "message": "Stopped", "moved": moved}
        except OSError as e:
            errors.append("%s: %s" % (os.path.basename(p), e.strerror or e))
        before += size
    return {"ok": not errors, "moved": moved, "bytes": moved_bytes,
            "message": "Moved %d to %s" % (moved, dest) if not errors
            else "Some items couldn't be moved:\n" + "\n".join(errors[:12])}


def files_op(req):
    op = req.get("op")
    try:
        if op == "ls":
            path = _fs_path(req.get("path") or os.path.expanduser("~"))
            res = {"ok": True, "path": path, "home": os.path.expanduser("~"), "user": _whoami(),
                   "readable": True, "writable": os.access(path, os.W_OK), "disk": _disk(path), "entries": []}
            if not os.path.isdir(path):
                return {"ok": False, "message": "%s isn't a folder (or doesn't exist)" % path, "path": path}
            try:
                names = os.listdir(path)
            except PermissionError:
                res["readable"] = False
                res["message"] = "Only root can look inside %s." % path
                return res
            res["total"] = len(names)
            for n in sorted(names, key=lambda x: x.lower())[:5000]:
                e = _entry(path, n)
                if e:
                    res["entries"].append(e)
            return res
        if op == "mkdir":
            path = _fs_path(req.get("path"))
            os.mkdir(path, 0o755)
            return {"ok": True, "message": "Made " + path}
        if op == "rename":
            src, dst = _fs_path(req.get("path")), _fs_path(req.get("to"))
            _fs_guard(src)
            if os.path.lexists(dst):
                return {"ok": False, "message": "%s already exists" % dst}
            os.rename(src, dst)
            return {"ok": True, "message": "Renamed to " + os.path.basename(dst)}
        if op == "move":
            return files_move(req)
        if op == "delete":
            done, errors = 0, []
            for p in req.get("paths") or []:
                p = _fs_path(p)
                _fs_guard(p)
                try:
                    if os.path.isdir(p) and not os.path.islink(p):
                        shutil.rmtree(p, onerror=lambda f, x, ei: errors.append("%s: %s" % (x, ei[1].strerror if hasattr(ei[1], "strerror") else ei[1])))
                    else:
                        os.remove(p)
                    done += 1
                except OSError as e:
                    errors.append("%s: %s" % (p, e.strerror))
            return {"ok": not errors, "message": ("Deleted %d" % done) if not errors else "Some items couldn't be deleted:\n" + "\n".join(errors[:12]),
                    "deleted": done}
        if op == "size":
            # Total bytes and file count of some items, for transfer progress and delete confirms.
            total, files, partial = 0, 0, False
            for p in req.get("paths") or []:
                p = _fs_path(p)
                if os.path.isdir(p) and not os.path.islink(p):
                    for root, dirs, fs in os.walk(p, onerror=lambda e: None):
                        for f in fs:
                            try:
                                total += os.lstat(os.path.join(root, f)).st_size
                                files += 1
                            except OSError:
                                partial = True
                else:
                    try:
                        total += os.lstat(p).st_size
                        files += 1
                    except OSError:
                        partial = True
            return {"ok": True, "bytes": total, "files": files, "partial": partial}
        if op == "du":
            path = _fs_path(req.get("path"))
            out, err = run_json(["du", "-x", "-d", "1", "-B1", path], timeout=600, any_exit=True)
            rows, total = [], None
            for line in (out or "").splitlines():
                size, _, p = line.partition("\t")
                if size.isdigit() and p:
                    if p == path:
                        total = int(size)
                    else:
                        rows.append({"path": p, "bytes": int(size)})
            rows.sort(key=lambda r: -r["bytes"])
            return {"ok": bool(rows) or total is not None, "message": err or "", "path": path, "total": total, "rows": rows[:40],
                    "partial": bool(err)}
    except (ValueError, OSError) as e:
        return {"ok": False, "message": getattr(e, "strerror", None) or str(e)}
    return {"ok": False, "message": "unknown file action"}


def files_transfer(direction):
    """--recv: a header line {"dest": DIR} then a tar stream, unpacked into DIR.
    --send: a header line {"dir": DIR, "names": [...]}; writes a tar of those items to stdout."""
    inp = sys.stdin.buffer
    try:
        req = json.loads(inp.readline().decode("utf-8"))
    except ValueError:
        sys.stderr.write("bad request\n")
        return 2
    if direction == "recv":
        dest = _fs_path(req.get("dest"))
        if not os.path.isdir(dest):
            sys.stderr.write("%s isn't a folder\n" % dest)
            return 2
        p = subprocess.Popen(["tar", "-x", "-f", "-", "--no-same-owner", "-C", dest], stdin=subprocess.PIPE, stderr=subprocess.PIPE)
        err = []
        t = threading.Thread(target=lambda: err.append(p.stderr.read()))
        t.start()
        try:
            while True:
                b = inp.read(1 << 20)
                if not b:
                    break
                p.stdin.write(b)
            p.stdin.close()
        except BrokenPipeError:
            pass
        code = p.wait()
        t.join()
        msg = (b"".join(err)).decode("utf-8", "replace").strip()
        print(json.dumps({"ok": code == 0, "message": msg[-1500:] or ("done" if code == 0 else "tar exit code %d" % code)}))
        return 0
    src = _fs_path(req.get("dir"))
    names = [n for n in (req.get("names") or []) if isinstance(n, str) and n and "/" not in n and n not in (".", "..")]
    if not names:
        sys.stderr.write("nothing to send\n")
        return 2
    return subprocess.call(["tar", "-c", "-f", "-", "-C", src, "--"] + names)


# Options that drive Linux-only parts (Incus, systemd, apt, ss, PERC, IPMI, the file browser).
WINDOWS_UNSUPPORTED = ("health", "health_write", "instance", "instance_config", "instance_apply", "ipmi", "ipmi_loop", "backups", "tools", "services",
                       "upgradable", "incus_options", "desktop_setup", "agent_setup", "launch", "files", "recv",
                       "send", "network", "logins", "forget_drives")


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
    ap.add_argument("--alert-config", action="store_true", help="print the alert rules, defaults and overrides as one JSON line (for the desktop app)")
    ap.add_argument("--mute-alert", nargs=2, metavar=("KEY", "LEVEL"),
                    help="mute a known alert while it stays at LEVEL (warn or crit); it clears itself once the problem is gone. LEVEL off unmutes")
    ap.add_argument("--set-alert-config", metavar="B64", help="save alert overrides (base64 JSON) from the desktop app's settings page")
    ap.add_argument("--display-config", action="store_true", help="print the size-unit and clock settings as one JSON line")
    ap.add_argument("--set-display", nargs=2, metavar=("UNITS", "CLOCK"),
                    help="save how sizes and times are written: UNITS windows|binary|decimal (or -), CLOCK 12|24 (or -)")
    ap.add_argument("--discord-config", action="store_true", help="print the Discord alert settings as one JSON line (for the desktop app)")
    ap.add_argument("--set-discord-config", metavar="B64", help="save Discord alert settings (base64 JSON) from the desktop app")
    ap.add_argument("--discord-test", action="store_true", help="send a test message to the Discord webhook now")
    ap.add_argument("--weekly-config", action="store_true", help="print the weekly Discord report settings as one JSON line")
    ap.add_argument("--set-weekly-config", metavar="B64", help="save weekly report settings (base64 JSON) from the desktop app")
    ap.add_argument("--weekly-report", action="store_true", help="print this week's health report (what Discord would get)")
    ap.add_argument("--weekly-send", action="store_true", help="send this week's health report to Discord now")
    ap.add_argument("--health", action="store_true", help="check RAID and drive health now and print it (run as root)")
    ap.add_argument("--health-write", metavar="FILE", nargs="?", const=HEALTH_FILE,
                    help="check RAID and drive health and save it for the readings (root timer; default %s)" % HEALTH_FILE)
    ap.add_argument("--instance", nargs=2, metavar=("ACTION", "NAME"),
                    help="control a VM or container: %s" % ", ".join(INSTANCE_ACTIONS))
    ap.add_argument("--source", default="incus", choices=("incus", "lxd", "docker", "podman"), help="with --instance: incus (default), lxd, docker or podman")
    ap.add_argument("--arg", help="with --instance: snapshot name")
    ap.add_argument("--instance-config", metavar="NAME", help="an instance's settings and the choices for them as JSON (with --source; for the desktop app)")
    ap.add_argument("--instance-apply", metavar="NAME", help="change an instance's settings from JSON on stdin (with --source; for the desktop app)")
    ap.add_argument("--ipmi", action="store_true", help="read fans, power and board sensors from the BMC now and print them (run as root)")
    ap.add_argument("--ipmi-loop", metavar="FILE", nargs="?", const=IPMI_FILE,
                    help="read the BMC every 20 s into FILE for the readings (root service; default %s)" % IPMI_FILE)
    ap.add_argument("--backups", action="store_true", help="backup jobs found on this server (timers, cron, snapshot schedules) as JSON")
    ap.add_argument("--tools", action="store_true", help="which tools the app can use, installed or not, as JSON (for the desktop app)")
    ap.add_argument("--services", action="store_true", help="list systemd services and their state as JSON (for the desktop app)")
    ap.add_argument("--upgradable", action="store_true", help="list packages waiting to be updated as JSON (for the desktop app)")
    ap.add_argument("--incus-options", action="store_true", help="storage pools, profiles and image presets as JSON (for the desktop app)")
    ap.add_argument("--desktop-setup", metavar="NAME", help="install remote desktop in a VM; user and password as JSON on stdin (for the desktop app)")
    ap.add_argument("--agent-setup", metavar="NAME", help="check or set up the incus agent (Linux) or ServerPerf reporter (Windows) in a VM")
    ap.add_argument("--launch", action="store_true", help="create an instance from a JSON spec on stdin (for the desktop app)")
    ap.add_argument("--files", action="store_true", help="file browser action, as one JSON line on stdin (for the desktop app)")
    ap.add_argument("--recv", action="store_true", help="unpack a tar stream into a folder (header JSON line first; for the desktop app)")
    ap.add_argument("--send", action="store_true", help="write a tar of some items to stdout (header JSON line first; for the desktop app)")
    ap.add_argument("--network", action="store_true", help="network interfaces, connections and listening ports as JSON (with --stream: one line per interval; for the Network tab)")
    ap.add_argument("--logins", action="store_true", help="read SSH logins and failed attempts from the journal now and print them as JSON (the recorder keeps %s)" % LOGINS_FILE)
    ap.add_argument("--forget-drives", action="store_true", help="forget drives that went missing (after replacing one)")
    args = ap.parse_args()
    interval = max(0.5, args.interval or 2.0)

    if IS_WINDOWS:
        linux_only = [f for f in WINDOWS_UNSUPPORTED if getattr(args, f)]
        if linux_only:
            print(json.dumps({"ok": False, "os": "windows", "error": "--%s is not available on Windows servers yet"
                              % linux_only[0].replace("_", "-")}, separators=(",", ":")))
            return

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

    if args.mute_alert:
        try:
            out = ack_alert(args.mute_alert[0], args.mute_alert[1],
                            path=os.path.join(os.path.dirname(args.alerts_file) or ".", "alert-acks.json"))
        except (ValueError, OSError) as e:
            out = {"ok": False, "error": "could not change the mute: %s" % e}
        print(json.dumps(out, separators=(",", ":")))
        return
    if args.alert_config or args.set_alert_config:
        try:
            out = set_alert_config(args.alerts_file, args.set_alert_config) if args.set_alert_config else alert_config(args.alerts_file)
        except (ValueError, OSError) as e:
            out = {"error": "could not save alert settings: %s" % e}
        print(json.dumps(out, separators=(",", ":")))
        return
    if args.display_config or args.set_display:
        try:
            out = set_display(*[None if a == "-" else a for a in args.set_display]) if args.set_display else load_display()
            out["choices"] = sorted(UNIT_SYSTEMS)
        except (ValueError, OSError) as e:
            out = {"error": "could not save display settings: %s" % e}
        print(json.dumps(out, separators=(",", ":")))
        return
    if args.discord_config or args.set_discord_config:
        try:
            out = set_discord_config(args.set_discord_config) if args.set_discord_config else discord_config()
        except (ValueError, OSError) as e:
            out = {"error": "could not save Discord settings: %s" % e}
        print(json.dumps(out, separators=(",", ":")))
        return
    if args.discord_test:
        print(json.dumps(discord_test(), separators=(",", ":")))
        return
    if args.weekly_config or args.set_weekly_config:
        try:
            out = set_weekly_config(args.set_weekly_config) if args.set_weekly_config else weekly_config()
        except (ValueError, OSError) as e:
            out = {"error": "could not save weekly report settings: %s" % e}
        print(json.dumps(out, separators=(",", ":")))
        return
    if args.weekly_report:
        r = weekly_preview(args.db)
        print(r.get("text") or r.get("message"))
        return
    if args.weekly_send:
        print(json.dumps(weekly_preview(args.db, send=True), separators=(",", ":")))
        return
    if args.incus_options:
        print(json.dumps(incus_options(), separators=(",", ":")))
        return
    if args.desktop_setup:
        try:
            spec = json.loads(sys.stdin.readline() or "{}")
        except ValueError:
            spec = None
        emit(desktop_setup(args.desktop_setup, spec) if isinstance(spec, dict) else {"ok": False, "message": "bad request"})
        return
    if args.agent_setup:
        emit(agent_setup(args.agent_setup))
        return
    if args.launch:
        try:
            spec = json.loads(sys.stdin.readline() or "{}")
        except ValueError:
            spec = None
        emit(launch_instance(spec) if isinstance(spec, dict) else {"ok": False, "message": "bad launch request"})
        return
    if args.upgradable:
        print(json.dumps(list_upgradable(), separators=(",", ":")))
        return
    if args.services:
        print(json.dumps(list_services(), separators=(",", ":")))
        return
    if args.tools:
        print(json.dumps(tools_report(), separators=(",", ":")))
        return
    if args.files:
        try:
            req = json.loads(sys.stdin.readline() or "{}")
        except ValueError:
            req = {}
        print(json.dumps(files_op(req), separators=(",", ":")))
        return
    if args.recv or args.send:
        sys.exit(files_transfer("recv" if args.recv else "send"))
    if args.network:
        try:
            network_main(args.interval or 2, args.stream)
        except (KeyboardInterrupt, BrokenPipeError):
            pass
        return
    if args.logins:
        w = LoginWatcher(path=None)
        w.save_state = lambda: None   # look only: known addresses are the recorder's to keep
        w.write = lambda now: None
        w.poll(time.time())
        print(json.dumps(w.report(time.time()), indent=2))
        return
    if args.backups:
        print(json.dumps(backups_report(), separators=(",", ":")))
        return
    if args.instance_config or args.instance_apply:
        print(json.dumps(settings_main(args.instance_config or args.instance_apply, args.source, bool(args.instance_apply)), separators=(",", ":")))
        return
    if args.instance:
        print(json.dumps(instance_action(args.instance[0], args.instance[1], args.source, args.arg), separators=(",", ":")))
        return
    if args.ipmi:
        print(json.dumps(ipmi_read(), indent=2))
        return
    if args.ipmi_loop:
        try:
            ipmi_loop(args.ipmi_loop)
        except KeyboardInterrupt:
            pass
        return
    if args.forget_drives:
        try:
            os.remove(KNOWN_DRIVES_FILE)
        except FileNotFoundError:
            pass
        if os.path.exists(HEALTH_FILE):
            write_health(HEALTH_FILE)
        print("Forgot the remembered drives; the next check lists only the drives present now.")
        return
    if args.health or args.health_write:
        h = write_health(args.health_write) if args.health_write else collect_health()
        if args.health:
            print(json.dumps(h, indent=2))
        return

    if args.alert_rules:
        rules, err = load_rules(args.alerts_file)
        if err:
            sys.stderr.write(err + "\n")
        print(json.dumps({"rules": rules}, indent=2))
        return

    if IS_WINDOWS:
        s = serverstat_win.WinSampler(nvidia_gpus, watch_updates=args.stream)
    else:
        watcher = InstanceWatcher(max(5.0, interval))
        if args.stream:
            watcher.start()
        elif watcher.enabled:
            watcher.poll()          # one-shot: two quick polls give CPU and network rates
            time.sleep(1.0)
            watcher.poll()
        system = SystemWatcher()
        if args.stream:
            system.start()
        elif system.enabled:
            system.poll()
        s = Sampler(watcher, system, BackupWatcher().start() if args.stream else None)
    ai = AiWatcher()
    if args.stream:
        ai.start()
    else:
        ai.poll()
    engine = AlertEngine(args.alerts_file)
    engine.seed(args.db)

    def sample():
        r = s.sample()
        ai.add_to(r)
        r["alerts"], _ = engine.update(summarize(r), time.time())
        if engine.muted:
            r["muted_alerts"] = engine.muted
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
