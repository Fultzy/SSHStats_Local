"""serverstat_win.py - the Windows half of serverstat.py.

serverstat.py imports this on Windows (Windows Server 2016 and later, Windows
10/11) and uses WinSampler in place of its Linux Sampler. The samples have the
same shape as on Linux, plus "os": "windows", so the desktop app, the console
viewer, the history recorder, alerts and Discord all work unchanged.

The numbers come from Windows' own performance counters and WMI (CIM), read by
one long-lived PowerShell helper so each sample costs a few small queries
rather than a new process. Like the Linux side it needs nothing but Python's
standard library and what Windows ships with.
"""
import base64
import json
import os
import socket
import subprocess
import sys
import threading
import time

CREATE_NO_WINDOW = 0x08000000

# One request per line on stdin ("fast" or "slow"), one JSON answer per line on stdout.
# Raw counters only: Python works out the rates itself from two readings, as on Linux.
HELPER_PS = r"""
$ErrorActionPreference = 'SilentlyContinue'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
function Cim($cls, $filter) {
  if ($filter) { return @(Get-CimInstance -ClassName $cls -Filter $filter -ErrorAction SilentlyContinue) }
  return @(Get-CimInstance -ClassName $cls -ErrorAction SilentlyContinue)
}
function Fast {
  $o = [ordered]@{}
  $o.cpu = @(Cim 'Win32_PerfRawData_PerfOS_Processor' | ForEach-Object {
    [ordered]@{ n = [string]$_.Name; idle = [uint64]$_.PercentProcessorTime; ts = [uint64]$_.Timestamp_Sys100NS } })
  $o.disk = @(Cim 'Win32_PerfRawData_PerfDisk_PhysicalDisk' "Name != '_Total'" | ForEach-Object {
    [ordered]@{ n = [string]$_.Name; r = [uint64]$_.DiskReadBytesPersec; w = [uint64]$_.DiskWriteBytesPersec } })
  $o.net = @(Cim 'Win32_PerfRawData_Tcpip_NetworkInterface' | ForEach-Object {
    [ordered]@{ n = [string]$_.Name; rx = [uint64]$_.BytesReceivedPersec; tx = [uint64]$_.BytesSentPersec } })
  $m = Cim 'Win32_PerfRawData_PerfOS_Memory' | Select-Object -First 1
  $os = Cim 'Win32_OperatingSystem' | Select-Object -First 1
  $o.mem = [ordered]@{
    total = [uint64]$os.TotalVisibleMemorySize * 1024
    free = [uint64]$os.FreePhysicalMemory * 1024
    available = [uint64]$m.AvailableBytes
    standby = [uint64]$m.StandbyCacheCoreBytes + [uint64]$m.StandbyCacheNormalPriorityBytes + [uint64]$m.StandbyCacheReserveBytes
    modified = [uint64]$m.ModifiedPageListBytes
  }
  $pf = @(Cim 'Win32_PageFileUsage')
  $o.pagefile = [ordered]@{
    total = [uint64](($pf | Measure-Object -Property AllocatedBaseSize -Sum).Sum) * 1048576
    used = [uint64](($pf | Measure-Object -Property CurrentUsage -Sum).Sum) * 1048576
  }
  if ($os.LastBootUpTime) { $o.uptime = [int64]((Get-Date) - $os.LastBootUpTime).TotalSeconds }
  $o.volumes = @(Cim 'Win32_LogicalDisk' 'DriveType=3' | Where-Object { $_.Size } | ForEach-Object {
    [ordered]@{ id = [string]$_.DeviceID; fs = [string]$_.FileSystem; label = [string]$_.VolumeName; size = [uint64]$_.Size; free = [uint64]$_.FreeSpace } })
  $o.thermal = @(Cim 'Win32_PerfRawData_Counters_ThermalZoneInformation' | ForEach-Object {
    $k = if ($_.HighPrecisionTemperature) { [double]$_.HighPrecisionTemperature / 10.0 } else { [double]$_.Temperature }
    [ordered]@{ n = [string]$_.Name; k = $k } })
  $o.mhz = [int](@(Cim 'Win32_Processor' | Measure-Object -Property CurrentClockSpeed -Maximum).Maximum)
  return $o
}
function Slow {
  $o = [ordered]@{}
  $os = Cim 'Win32_OperatingSystem' | Select-Object -First 1
  $o.caption = [string]$os.Caption
  $o.build = [string]$os.BuildNumber
  $o.computer = [string]$env:COMPUTERNAME
  $cpus = @(Cim 'Win32_Processor')
  $o.cpu_model = if ($cpus.Count) { ([string]$cpus[0].Name).Trim() } else { '' }
  $o.sockets = $cpus.Count
  # Automatic services that stopped with an error: the closest thing to systemd's failed units.
  # 1077 = never started since boot, which many delayed or trigger-start services report.
  $o.failed = @(Cim 'Win32_Service' "StartMode='Auto' AND State='Stopped'" | Where-Object { $_.ExitCode -ne 0 -and $_.ExitCode -ne 1077 } | ForEach-Object {
    [ordered]@{ unit = [string]$_.Name; sub = 'stopped (exit ' + $_.ExitCode + ')'; description = [string]$_.DisplayName } })
  $why = @()
  if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') { $why += 'Windows Update' }
  if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') { $why += 'Windows features' }
  $o.reboot = $why
  return $o
}
$in = [Console]::In
while ($true) {
  $cmd = $in.ReadLine()
  if ($cmd -eq $null -or $cmd -eq 'quit') { break }
  try {
    if ($cmd -eq 'slow') { $o = Slow } else { $o = Fast }
  } catch { $o = @{ error = [string]$_ } }
  [Console]::Out.WriteLine((ConvertTo-Json -InputObject $o -Compress -Depth 5))
  [Console]::Out.Flush()
}
"""

# Counting pending Windows updates asks Windows Update itself, which takes from a few
# seconds to a few minutes, so it runs in its own process now and then.
UPDATES_PS = r"""
$ErrorActionPreference = 'Stop'
try {
  $s = (New-Object -ComObject Microsoft.Update.Session).CreateUpdateSearcher()
  $r = $s.Search('IsInstalled=0 and IsHidden=0 and Type=''Software''')
  $all = 0; $sec = 0; $names = @()
  foreach ($u in $r.Updates) {
    $all++
    $isSec = [bool]$u.MsrcSeverity
    foreach ($c in $u.Categories) { if ($c.Name -eq 'Security Updates' -or $c.Name -eq 'Critical Updates') { $isSec = $true } }
    if ($isSec) { $sec++ }
    if ($names.Count -lt 20) { $names += [string]$u.Title }
  }
  [Console]::Out.WriteLine((ConvertTo-Json -Compress -InputObject ([ordered]@{ updates = $all; security_updates = $sec; titles = $names })))
} catch {
  [Console]::Out.WriteLine((ConvertTo-Json -Compress -InputObject @{ error = [string]$_.Exception.Message }))
}
"""

UPDATES_FILE = os.path.expanduser("~/serverperf/win-updates.json")
UPDATES_EVERY = 6 * 3600


def _encoded(script):
    return base64.b64encode(script.encode("utf-16-le")).decode("ascii")


def _powershell():
    root = os.environ.get("SystemRoot") or r"C:\Windows"
    p = os.path.join(root, "System32", "WindowsPowerShell", "v1.0", "powershell.exe")
    return p if os.path.exists(p) else "powershell.exe"


def run_ps(script, timeout=120):
    """Run a PowerShell script and return its last JSON line, parsed (or None)."""
    try:
        out = subprocess.run([_powershell(), "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                              "-EncodedCommand", _encoded(script)],
                             stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, stdin=subprocess.DEVNULL,
                             timeout=timeout, creationflags=CREATE_NO_WINDOW).stdout
    except (OSError, subprocess.SubprocessError):
        return None
    for line in reversed(out.decode("utf-8", "replace").splitlines()):
        line = line.strip()
        if line.startswith("{"):
            try:
                return json.loads(line)
            except ValueError:
                return None
    return None


class Helper:
    """The long-lived PowerShell helper. Restarted if it dies."""

    def __init__(self):
        self.p = None
        self.lock = threading.Lock()

    def _start(self):
        self.p = subprocess.Popen([_powershell(), "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                                   "-EncodedCommand", _encoded(HELPER_PS)],
                                  stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                  creationflags=CREATE_NO_WINDOW)

    def ask(self, what):
        with self.lock:
            for _ in range(2):
                try:
                    if self.p is None or self.p.poll() is not None:
                        self._start()
                    self.p.stdin.write((what + "\n").encode("ascii"))
                    self.p.stdin.flush()
                    while True:
                        line = self.p.stdout.readline()
                        if not line:
                            raise OSError("helper stopped")
                        line = line.decode("utf-8", "replace").strip()
                        if line.startswith("{"):
                            return json.loads(line)
                except (OSError, ValueError):
                    try:
                        self.p.kill()
                    except Exception:
                        pass
                    self.p = None
            return {}

    def close(self):
        try:
            if self.p is not None:
                self.p.stdin.write(b"quit\n")
                self.p.stdin.flush()
        except OSError:
            pass


def read_updates():
    try:
        with open(UPDATES_FILE) as f:
            d = json.load(f)
        return d if isinstance(d, dict) else None
    except (OSError, ValueError):
        return None


def check_updates():
    """Ask Windows Update how many updates are waiting, and remember the answer."""
    r = run_ps(UPDATES_PS, timeout=900)
    if not isinstance(r, dict):
        r = {"error": "Windows Update did not answer"}
    r["checked"] = int(time.time())
    try:
        os.makedirs(os.path.dirname(UPDATES_FILE), exist_ok=True)
        tmp = UPDATES_FILE + ".%d.tmp" % os.getpid()
        with open(tmp, "w") as f:
            json.dump(r, f)
        os.replace(tmp, UPDATES_FILE)
    except OSError:
        pass
    return r


class UpdateWatcher:
    """Re-checks Windows Update every few hours in the background (stream and recorder only)."""

    def start(self):
        threading.Thread(target=self._run, name="windows update", daemon=True).start()
        return self

    def _run(self):
        while True:
            u = read_updates()
            age = time.time() - (u or {}).get("checked", 0)
            if age >= UPDATES_EVERY:
                check_updates()
                age = 0
            time.sleep(max(60, UPDATES_EVERY - age))


# Adapters that carry no traffic of their own (or only copies of a real card's).
VIRTUAL_NET = ("vethernet", "hyper-v virtual", "loopback", "isatap", "teredo", "wan miniport",
               "pseudo", "6to4", "ip-https", "kernel debug", "bluetooth", "tap-windows", "wireguard")


def net_kind(name):
    n = name.lower()
    return "virtual" if any(v in n for v in VIRTUAL_NET) else "physical"


def disk_label(perf_name):
    """'0 C: D:' (the counter's instance name) -> 'Disk 0 (C: D:)'."""
    num, _, letters = perf_name.partition(" ")
    return "Disk %s (%s)" % (num, letters) if letters.strip() else "Disk " + num


class WinSampler:
    """Builds the same report as serverstat.Sampler, from Windows counters."""

    SLOW_EVERY = 60

    def __init__(self, nvidia_gpus=None, watch_updates=False):
        self.helper = Helper()
        self.nvidia_gpus = nvidia_gpus or (lambda: [])
        self.slow, self.slow_at = {}, 0
        if watch_updates:
            UpdateWatcher().start()
        self.t = time.time()
        self.prev = self.helper.ask("fast")

    def _slow(self, now):
        if now - self.slow_at >= self.SLOW_EVERY or not self.slow:
            s = self.helper.ask("slow")
            if s:
                self.slow, self.slow_at = s, now
        return self.slow

    def sample(self):
        now = time.time()
        cur = self.helper.ask("fast")
        prev, dt = self.prev, now - self.t
        slow = self._slow(now)
        report = {
            "version": 1,
            "os": "windows",
            "os_name": slow.get("caption") or "Windows",
            "host": slow.get("computer") or socket.gethostname(),
            "time": int(now),
            "uptime_seconds": cur.get("uptime"),
            "cpu": self._cpu(prev, cur, slow),
            "memory": self._memory(cur),
            "temps": self._temps(cur),
            "gpus": self.nvidia_gpus(),
            "disks": self._disks(cur),
            "disk_io": self._rates(prev.get("disk"), cur.get("disk"), dt, ("r", "w"), ("read_bps", "write_bps"), disk_label),
            "network": self._network(prev, cur, dt),
            "system": self._system(slow),
        }
        if cur:
            self.prev, self.t = cur, now
        return report

    @staticmethod
    def _cpu(prev, cur, slow):
        before = {c["n"]: c for c in prev.get("cpu") or []}
        usage = {}
        for c in cur.get("cpu") or []:
            p = before.get(c["n"])
            if not p:
                continue
            dts = c["ts"] - p["ts"]
            if dts <= 0:
                continue
            # PercentProcessorTime's raw value counts idle time (an "inverse" timer).
            busy = 100.0 * (1.0 - float(c["idle"] - p["idle"]) / dts)
            usage[c["n"]] = round(min(100.0, max(0.0, busy)), 1)
        cores = sorted((k for k in usage if k.isdigit()), key=int)
        count = len([c for c in cur.get("cpu") or [] if c["n"].isdigit()]) or os.cpu_count() or 1
        return {
            "model": slow.get("cpu_model") or "",
            "usage_percent": usage.get("_Total"),
            "per_core_percent": [usage[k] for k in cores],
            "freq_mhz": cur.get("mhz") or None,
            "load_avg": [],      # Windows has no load average
            "count": count,
        }

    @staticmethod
    def _memory(cur):
        m, pf = cur.get("mem") or {}, cur.get("pagefile") or {}
        total = m.get("total") or 0
        avail = m.get("available") or m.get("free") or 0
        used = max(0, total - avail)
        stotal, sused = pf.get("total") or 0, pf.get("used") or 0
        return {
            "total_bytes": total,
            "used_bytes": used,
            "available_bytes": avail,
            "cached_bytes": (m.get("standby") or 0) + (m.get("modified") or 0),
            "used_percent": round(100.0 * used / total, 1) if total else None,
            "swap_total_bytes": stotal,
            "swap_used_bytes": sused,
            "swap_used_percent": round(100.0 * sused / stotal, 1) if stotal else 0.0,
        }

    @staticmethod
    def _temps(cur):
        sensors = []
        for z in cur.get("thermal") or []:
            k = z.get("k") or 0
            if k <= 200:      # zero or bogus
                continue
            label = (z.get("n") or "zone").split("\\")[-1].lstrip("_").replace("TZ.", "") or "zone"
            sensors.append({"chip": "acpi", "label": label, "celsius": round(k - 273.15, 1)})
        return {"cpu_celsius": max((s["celsius"] for s in sensors), default=None), "sensors": sensors}

    @staticmethod
    def _disks(cur):
        out = []
        for v in cur.get("volumes") or []:
            size, free = v.get("size") or 0, v.get("free") or 0
            used = max(0, size - free)
            out.append({
                "device": v["id"], "mount": v["id"] + "\\", "fs": (v.get("fs") or "").lower(),
                "label": v.get("label") or "",
                "total_bytes": size, "used_bytes": used, "free_bytes": free,
                "used_percent": round(100.0 * used / size, 1) if size else 0.0,
            })
        return out

    @staticmethod
    def _rates(prev, cur, dt, raw_keys, out_keys, name_fn=None):
        before = {x["n"]: x for x in prev or []}
        res = []
        for x in sorted(cur or [], key=lambda x: x["n"]):
            p = before.get(x["n"])
            if not p or dt <= 0:
                continue
            d = {"name": name_fn(x["n"]) if name_fn else x["n"]}
            for rk, ok in zip(raw_keys, out_keys):
                d[ok] = max(0, int((x[rk] - p[rk]) / dt))
            res.append(d)
        return res

    def _network(self, prev, cur, dt):
        entries = self._rates(prev.get("net"), cur.get("net"), dt, ("rx", "tx"), ("rx_bps", "tx_bps"))
        for e in entries:
            e["kind"] = net_kind(e["name"])
        phys = [e for e in entries if e["kind"] == "physical"]
        pick = set(id(e) for e in (phys or entries))
        for e in entries:
            e["counted"] = id(e) in pick
        return entries

    @staticmethod
    def _system(slow):
        sy = {"failed_units": slow.get("failed") or [], "errors": [], "manager": "windows"}
        reboot = slow.get("reboot")
        if reboot is not None:
            sy["reboot_required"] = bool(reboot)
            if reboot:
                sy["reboot_pkgs"] = reboot
        u = read_updates()
        if u and u.get("error") is None and u.get("updates") is not None:
            sy["updates"] = u["updates"]
            sy["security_updates"] = u.get("security_updates") or 0
            sy["apt_checked"] = u.get("checked")
            sy["update_titles"] = u.get("titles") or []
        elif u and u.get("error"):
            sy["errors"].append("Windows Update: " + str(u["error"])[:200])
        return sy


def uptime_seconds():
    try:
        import ctypes
        f = ctypes.windll.kernel32.GetTickCount64
        f.restype = ctypes.c_uint64
        return int(f() // 1000)
    except Exception:
        return None


def fix_stdout():
    """Over SSH Windows hands Python a legacy code page; JSON is ASCII anyway, the --text view isn't."""
    for s in (sys.stdout, sys.stderr):
        try:
            s.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass
