# ServerPerf

Live health dashboard for an Ubuntu server, viewed from a Windows console over SSH.
The live view starts the collector over SSH and it stops when you close the window.
An optional recorder service on the server keeps a history of readings, which
`serverperf -History 24h` shows as charts.

Tracks CPU (total, per core, frequency, load), CPU and other sensor temperatures,
memory and swap, NVIDIA GPUs (through `nvidia-smi`) and AMD GPUs (through the
`amdgpu` driver), each mounted disk's used and free space, disk I/O and network rates.

## Screenshots

All server details in these pictures are made up or blanked out (see `docs/demo`).

**Desktop app** (Windows, sits in the tray): live overview, history, VMs and containers, backups, files and settings.

![Desktop app, live overview](docs/screenshots/app-live.gif)

| | |
|---|---|
| ![History tab](docs/screenshots/app-history.png) | ![Instances tab](docs/screenshots/app-instances.png) |
| History: charts for 1h to 1y with min, average and max | Instances: Incus VMs and containers with start, stop, snapshots and shell |
| ![Backups tab](docs/screenshots/app-backups.png) | ![Settings tab](docs/screenshots/app-settings.png) |
| Backups: server jobs, PC backups and the backup order | Settings: alert limits, refresh rate, startup |

More: [Overview](docs/screenshots/app-overview.png) · [Files](docs/screenshots/app-files.png)

**Web dashboard** (any browser on your home network):

![Web dashboard tour](docs/screenshots/web-tour.gif)

| | |
|---|---|
| ![Web overview](docs/screenshots/web-overview.png) | ![Web history](docs/screenshots/web-history.png) |
| ![Web instances](docs/screenshots/web-instances.png) | ![Web backups](docs/screenshots/web-backups.png) |

**Console viewer** (`serverperf` in any Windows terminal):

![Console live view](docs/screenshots/console-live.gif)

![Console history view](docs/screenshots/console-history.png)

## Files

- `server/serverstat.py` runs on Ubuntu. Python 3 standard library only.
- `server/install.sh` installs or updates it on the server and sets up the history recorder service.
- `server/serverstat_win.py` and `server/install-windows.ps1` are the same for a Windows server
  (see [Windows servers](#server-setup-windows-server)).
- `server/serverperf-web.py` and `server/web/index.html` are the web dashboard (any browser on your home network).
- `server/serverperf-discord.py` is the Discord command bot (`/status`, `/restart win11`).
- `windows/serverperf.ps1` is the live console viewer.
- `windows/serverperf.cmd` launches it without changing the PowerShell execution policy.
- `windows/install.ps1` installs or updates the viewer and the desktop app, and adds the `serverperf` command.
- `desktop/ServerPerfApp` is the desktop app (C#, WPF, .NET Framework 4.8). GitHub Actions builds
  `ServerPerfApp.exe` on every push and attaches it to a release named `app-<branch>`.

## Server setup (Ubuntu)

Easiest, from the desktop app: add the server (title bar server menu > Add a server; SSH key
login has to work first). The app asks the server what it runs, and when ServerPerf isn't there
it opens an install window: tick the parts you want, type your sudo password on the server once,
and the installer runs right there with its output in the window. The password goes to `sudo`
over the SSH connection and isn't saved. The server menu's *Install or repair ServerPerf* opens
the same window later; once the server has the admin helper (server controls), a reinstall needs
no password at all. The web dashboard's password is made up for you and shown in the window.

Or paste this into Windows PowerShell. It downloads `serverstat.py` to
`~/serverperf` on the server and installs the history recorder service (it asks
for your sudo password once). Run it again any time to update.

```
ssh -t you@server "curl -fsSL https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/server/install.sh | bash"
```

Or by hand, without the recorder:

1. Copy the script over. From Windows PowerShell:
   ```
   ssh you@server "mkdir -p ~/serverperf"
   scp server\serverstat.py you@server:~/serverperf/
   ```
2. Check it on the server: `python3 ~/serverperf/serverstat.py --text`
3. Optional, for more temperature sensors: `sudo apt install lm-sensors && sudo sensors-detect`
   (answer the defaults, then reboot or `sudo systemctl restart kmod`).
4. NVIDIA GPU: works when `nvidia-smi` runs (it comes with the NVIDIA driver).

Python 3 ships with Ubuntu, so nothing else is needed.

## Server setup (Windows Server)

A Windows machine can be watched too: Windows Server 2016 or later (2025 included, Desktop
Experience or Core), or Windows 10/11. It runs the same `serverstat.py`, with
`serverstat_win.py` reading Windows' performance counters, so live readings, History, alerts,
Discord and the weekly report all work. The Linux-only parts (Instances, Network, Backups and
Files tabs, and the services, updates and power controls) are hidden for Windows servers.

1. Turn on the OpenSSH server. In PowerShell as administrator on the Windows server:
   ```
   Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
   Set-Service sshd -StartupType Automatic
   Start-Service sshd
   ```
   (Windows Server 2025 already has it: `Start-Service sshd` and `Set-Service sshd -StartupType Automatic` are enough.)
2. Add your PC's SSH key. Show it on your PC with `type $env:USERPROFILE\.ssh\id_ed25519.pub`
   (make one first with `ssh-keygen -t ed25519` if that file doesn't exist). For an administrator
   account (the usual case) Windows reads keys from `C:\ProgramData\ssh\administrators_authorized_keys`,
   not your user folder. On the server, in PowerShell as administrator, with your key pasted in:
   ```
   Add-Content -Encoding ascii $env:ProgramData\ssh\administrators_authorized_keys 'ssh-ed25519 AAAA...your key... you@pc'
   icacls $env:ProgramData\ssh\administrators_authorized_keys /inheritance:r /grant Administrators:F /grant SYSTEM:F
   ```
   Check that `ssh you@winserver` from your PC now logs in without a password.
3. In the desktop app, add the server (title bar server menu > Add a server). The app asks the server
   what it runs and offers to install ServerPerf; for a Windows server it installs it right there with
   progress (Python 3 from python.org first, if there's none). The server menu's
   *Install or repair ServerPerf* does the same later, and the Update button keeps it up to date.

   By hand instead, in PowerShell as administrator on the server:
   ```
   & ([scriptblock]::Create((irm https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/server/install-windows.ps1)))
   ```
   It puts `serverstat.py`, `serverstat_win.py` and `serverstat.cmd` in `%USERPROFILE%\serverperf`,
   and adds the *ServerPerf recorder* scheduled task (runs at startup, as you, signed in or not).

Temperatures come from ACPI thermal zones, which many servers and all VMs don't have; NVIDIA GPUs
show when `nvidia-smi` works. Windows has no load average, so the CPU card shows threads instead.

## AI rig

For a computer whose graphics cards matter most. Pick **AI rig** under *What is it?* when adding it in
the desktop app (or tick *AI rig* in the server menu later; kept on this PC in `server-types.txt`).
It runs the same collector as any other server, with the same history and alerts, but:

- Overview and Home start with the graphics cards: usage, VRAM, temperature, power, fan, driver.
- An **AI models** card lists the models loaded in Ollama, vLLM, llama.cpp, SGLang or LM Studio, warns
  when a model doesn't fit in VRAM and partly runs on the CPU, and shows which programs hold VRAM.
- A **Remote desktop** button at the top right, next to the usual terminal button in the title bar. It shows the computer's
  own screen, through the SSH connection (or straight to it when its port 3389 can be reached).

Setting up an Ubuntu desktop:

1. On the rig: `sudo apt install -y openssh-server`
2. On your PC, so SSH logs in without a password (use the rig's user and address):
   ```
   type $env:USERPROFILE\.ssh\id_ed25519.pub | ssh you@rig "mkdir -p ~/.ssh && cat >> ~/.ssh/authorized_keys && chmod 700 ~/.ssh && chmod 600 ~/.ssh/authorized_keys"
   ```
3. In the app, *Add a server*, `you@rig`, type AI rig. It offers to install ServerPerf there.
4. For Remote desktop, on the rig (Ubuntu 24.04 or newer): Settings > System > Remote Desktop >
   Remote Login, unlock, turn it on, and choose a user name and password. xrdp works too.

NVIDIA cards need NVIDIA's driver for usage, VRAM and power. On Ubuntu's open driver (nouveau) only
temperature and fan show. Kepler cards (2012-2014, like the Quadro K5200) and older should stay on it:
current NVIDIA drivers no longer support them, so Server tools doesn't offer the driver for those.

## Windows setup

1. Windows 10 and 11 include the OpenSSH client. Check with `ssh -V` in a terminal.
   If it is missing: Settings > System > Optional features > Add "OpenSSH Client".
2. Recommended: set up key login so you are not asked for a password each time.
   ```
   ssh-keygen -t ed25519
   type $env:USERPROFILE\.ssh\id_ed25519.pub | ssh you@server "mkdir -p ~/.ssh && cat >> ~/.ssh/authorized_keys"
   ```
   A password prompt also works; you just type it at each connect.
3. Install the viewer by pasting this into PowerShell (put in your own server).
   It downloads the files to `$HOME\serverperf`, saves your server as the default
   and adds the folder to your PATH. Run it again any time to update.
   ```
   & ([scriptblock]::Create((irm https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/windows/install.ps1))) -Server you@server
   ```
   Open a new terminal afterwards so the PATH change applies everywhere.
   Or copy the `windows` folder anywhere by hand.

## Updating from the app

The desktop app checks GitHub's `main` branch every 10 minutes (and when you
bring its window up). When this PC or one of your servers is behind, a yellow
**Update** button breathes in the title bar. Press it and it:

1. updates each server that needs it, over the app's SSH connection, with live
   output. It runs `sudo serverperf-admin self-update`: the root helper asks
   GitHub for the newest commit on `main`, downloads `install.sh` of exactly
   that commit from this repository, and runs it for you, keeping the options
   you installed with (`--no-web` and so on). No password prompt, and nothing
   else (no branch, no URL) can be passed in.
2. updates this PC: ServerPerf closes, `install.ps1` of the same commit runs in a
   PowerShell window, swaps in the new app and starts it again. If GitHub is
   still building the new app after a merge (about 5 minutes), it waits for that
   first.

Settings > **ServerPerf updates** shows what's installed where, with **Check
now**. Both installers now write down the commit they installed
(`~/serverperf/version.json` on the server, `$HOME\serverperf\installed.json`
and the `.exe`'s version on the PC), which is what the check compares. A server
without the admin helper yet (installed before it existed, or with `--no-controls`)
asks for your sudo password on it once, in the app, and is then updated the same way
as a first install.

## Usage

```
serverperf                       # the default server saved by install.ps1
serverperf you@server
serverperf you@server -Interval 1
serverperf you@server -Port 2222 -RemoteScript /opt/serverperf/serverstat.py
serverperf -HideMounts /boot/efi,/mnt/scratch   # disks to leave out (default: EFI partitions)
serverperf -Units binary -Clock 12               # 1.5 GiB and 2:05 PM for this run
serverperf -Network                              # who the server is talking to (see Network below)
```

### Units and time

Sizes and clock times follow one setting, chosen in the desktop app under
**Settings** > **Units and time**:

| Sizes     | Steps of | Labels          | Like             |
|-----------|----------|-----------------|------------------|
| `windows` (default) | 1024 | KB, MB, GB, TB | Windows Explorer |
| `binary`  | 1024     | KiB, MiB, GiB, TiB | Linux tools   |
| `decimal` | 1000     | KB, MB, GB, TB  | drive labels, macOS |

Clock: `24` (14:05, default) or `12` (2:05 PM).

The app saves it in `%USERPROFILE%\serverperf\app-settings.json`, which the
console reads too (`-Units` and `-Clock` override it for one run), and copies it
to each server's `~/serverperf/display.json`, which Discord alerts, alert
messages and the web page use. Without the app, set it on the server with
`python3 ~/serverperf/serverstat.py --set-display binary 12` (use `-` to keep
one of the two as it is). Times inside Discord messages use Discord's own
clock style, which follows your Discord language setting.

Bars stretch to the window width, and the per-core CPU view is a grid sized to fit.
If the window is tall enough, a HISTORY block shows sparklines of CPU, memory,
network and disk I/O for this session (one column per sample, newest on the right).

## History

The recorder service (`serverperf-recorder`, set up by `server/install.sh`) runs
`serverstat.py --record` on the server. It takes a reading every 15 seconds into
`~/serverperf/history.db` (SQLite), keeps every reading for 7 days and 5-minute
averages (with min and max) for 400 days. It uses about 30 MB and almost no CPU.

```
serverperf -History 1h          # charts for the last hour
serverperf -History 24h
serverperf -History 7d          # also 30d, 1y, 90m ...
```

Each row is a chart across the window with min, average and max on the right:
CPU, CPU temperature, load, memory, swap, GPUs, each disk's used space, disk and
network rates, and the other temperature sensors.

`-History` also lists the alerts that were raised in that period, with when they
started and how long they lasted.

On the server: `systemctl status serverperf-recorder` to check it,
`python3 ~/serverperf/serverstat.py --history 24h` for the raw JSON, and
`curl -fsSL .../server/install.sh | bash -s -- --uninstall` to remove the service.

The screen redraws every interval (default 2 s). Colors: green below 70%,
yellow from 70%, red from 90%. If the connection drops it reconnects every 5 s.
Ctrl+C quits. Windows Terminal gives the best look; the old console works too.

You can also use the collector directly:

```
ssh you@server python3 ~/serverperf/serverstat.py            # one JSON snapshot
ssh you@server python3 ~/serverperf/serverstat.py --text     # one readable snapshot
ssh -t you@server python3 ~/serverperf/serverstat.py --stream --text   # live text, no Windows script
```

`--stream` without `--text` prints one JSON object per line, which is what the
viewer reads and what a desktop app can read later.

## Alerts

The server checks every reading against limits. While the live view is open,
an ALERTS line under the title shows what is wrong, the window title counts the
alerts, and Windows shows a notification when an alert starts, turns critical or
clears (`serverperf -NoPopups` turns the notifications off). With the recorder
installed, alerts are also logged while no viewer is open, and `-History` lists them.

Default limits (a value must stay past the limit for the time shown):

| What | Warning | Critical | For |
|---|---|---|---|
| CPU temperature | 80°C | 90°C | 30 s |
| Other temperature sensors (NVMe, board, ...) | 80°C | 90°C | 60 s |
| GPU temperature | 80°C | 90°C | 30 s |
| CPU usage | 95% | | 5 min |
| Memory used | 90% | 97% | 1 min |
| Swap used | 80% | | 5 min |
| Each disk's used space | 90% | 95% | at once |

An alert clears once the value is back by more than 2 (degrees or percent), so it
doesn't flap at the limit.

To change them, save the defaults to a file on the server and edit it:

```
python3 ~/serverperf/serverstat.py --alert-rules > ~/serverperf/alerts.json
nano ~/serverperf/alerts.json
```

Each rule has a `metric` (the same keys as the history, `*` and `?` allowed, for
example `disk:/mnt/bulk` or `temp:nvme*`), `warn` and/or `crit`, `for` in
seconds, and optionally `exclude` (a list of patterns), `hysteresis`, and
`"direction": "below"` for limits on the low side such as
`{"metric": "disk_free:/mnt/bulk", "direction": "below", "warn": 50e9}` (50 GB free).
The first rule that matches a value wins. Changes apply within a reading, with
no restart. Remove a rule to turn that alert off.

A failed backup (a failed systemd unit whose name or description mentions
backup, restic, borg, rsnapshot, rclone and the like) raises its own "Backup
failed" alert straight away; other failed services wait a minute.

### Muting a known problem

Every alert on the Overview has a **Mute** button, for problems you already
know about (a power supply left unplugged on purpose, say). A muted alert stays
quiet in the app, the tray and Discord while it stays at that level. It alerts
again if it gets worse (warning to critical), and the mute is dropped by itself
once the problem has stayed fixed for 15 minutes, so the same problem coming
back later alerts as usual. A reading that drops out for a moment (a restart,
a check that hasn't finished yet) keeps the mute. A muted "failed services"
alert still speaks up if a different service fails.
Muted alerts leave the banner at the top and are listed in Settings > **Muted
alerts**, each with an **Unmute** button. Mutes are
kept on the server in `~/serverperf/alert-acks.json`; from a shell:
`python3 ~/serverperf/serverstat.py --mute-alert "psu:PSU 1" warn` (or `off`).

### Alerts on your phone (Discord)

The recorder service can post alerts to a Discord channel through a webhook, so
they reach your phone even when the Windows PC is off.

1. In Discord, make a server for yourself (the **+** at the bottom of the server
   list > Create My Own) or use one you own, and pick a channel.
2. Channel settings (gear) > **Integrations** > **Webhooks** > **New Webhook** >
   **Copy Webhook URL**.
3. In the desktop app: **Settings** > **Discord alerts**, paste the address, tick
   what to send, and click **Save and send a test**.

Without the app: `python3 ~/serverperf/serverstat.py --discord-config` shows the
settings; they live in `~/serverperf/discord.json` (only your user can read it,
since anyone with the address can post to the channel), and
`python3 ~/serverperf/serverstat.py --discord-test` sends a test message.

What can be sent: disk full, high temperatures, failed backup, RAID or drive
problems, server offline, and everything else (CPU, memory, failed services,
updates, iDRAC sensors; off by default). Each message says when an alert starts,
turns critical, and (optionally) clears; "@everyone" on critical alerts is an
option. Alerts that were already open before the recorder restarted (after an
update) aren't sent twice.

"Server offline" comes from three places: the server says when it shuts down or
restarts, and when it's back up after a boot; and the desktop app, while it runs,
says when it can't reach the server for 5 minutes, and when it can again. A
server that dies with the PC off only shows up once it boots again.

If messages arrive in Discord but your phone stays quiet, set that channel's
notifications to **All Messages** (long-press the channel > Notifications).

### Discord commands

You can also ask the server things from Discord, and start or restart VMs and
containers, from your phone or anywhere else:

| Command | What it does |
| --- | --- |
| `/status` | CPU, memory, temperatures, disks, RAID, alerts, updates |
| `/instances` | VMs and containers and whether they're running |
| `/start NAME` | Start a VM or container |
| `/stop NAME` | Stop one (asks you to press a button first) |
| `/restart NAME` | Restart one (asks you to press a button first) |
| `/help` | The list above |

Typed versions work too (`!status`, `!restart win11`), and so does
`@ServerPerf status`. Only the Discord account that made the bot can use it;
anyone else gets "only the server's owner can use this bot".

This needs your own Discord bot (a webhook can only post, not listen). One-time setup:

1. Open <https://discord.com/developers/applications>, click **New Application**,
   name it `ServerPerf`, and accept.
2. On the **Bot** page: click **Reset Token**, then **Copy**. Further down, turn
   on **Message Content Intent** (for typed `!commands`) and **Save Changes**.
3. On the server, save the token (it asks for it; paste with right-click):
   `ssh -t you@server "python3 ~/serverperf/serverperf-discord.py --setup"`
4. It prints a link. Open it, pick your Discord server, and click **Authorize**.
5. Type `/status` in any channel the bot can see, or in a DM to the bot.

The bot runs as the `serverperf-discord` service (install.sh sets it up) and
connects out to Discord, so no ports are opened. The token lives in
`~/serverperf/discord-bot.json` (only your user can read it). Other commands:
`--show` (settings and whether it's connected), `--allow USER_ID` (let another
Discord account use it too), `--off` (forget the token), and `--preview status`
(print an answer without Discord). Logs: `journalctl -u serverperf-discord -n 30`.

### Weekly health report (Discord)

Once a week the recorder service also posts a health summary to the same Discord
webhook: a one-line verdict ("All healthy" or what needs a look), uptime and any
gaps in the readings, the week's alerts, each disk's free space and how fast it
grew (with a rough "full in" estimate), the RAID controller, volumes and every
drive's SMART counters (with what went up since last week's report), the
hottest CPU, GPU and sensor readings and when they happened, average and peak
CPU and memory, and updates waiting.

It goes out on **Monday at 8:00 US Central** unless you pick another day, time or
time zone in the desktop app (**Settings** > **Weekly health report**), where
**Save and send one now** sends one straight away. If the server is off at report
time, the report goes out when it's back (up to 12 hours late); otherwise it waits
for the next week. The first report after installing waits for the next
scheduled time.

Without the app: `python3 ~/serverperf/serverstat.py --weekly-report` prints
the report, `python3 ~/serverperf/serverstat.py --weekly-send` sends it now, and
the settings live in `~/serverperf/weekly.json`, for example
`{"enabled": true, "day": "mon", "time": "08:00", "tz": "America/Chicago"}`
(`"tz": ""` uses the server's own clock).

## VMs and containers

When `incus` or `docker` is on the server, each reading also lists their
instances: name, type, status, image, CPU (as a share of the whole server),
memory used and limit, disk, network rates and IP address. The console shows
them in an `INST` section, the recorder keeps `inst_cpu:<name>` and
`inst_mem:<name>`, and the desktop app has an Instances tab.

The user running the script needs to be allowed to ask: add it to the
`incus-admin` group for Incus (`sudo usermod -aG incus-admin $USER`) and to the
`docker` group for Docker, then log in again and rerun `server/install.sh` so the
recorder restarts. If it isn't allowed, the console and the app say so.

## Disk and RAID health

`server/install.sh` also sets up a small root timer (`serverperf-health.timer`)
that checks the disks every 5 minutes and saves the result in
`/var/lib/serverperf/disk-health.json`; every reading includes it. It uses:

- **Dell `perccli`** (or Broadcom `storcli`) for PERC / MegaRAID controllers:
  controller status, cache battery, each RAID volume's state (optimal, degraded,
  rebuilding, offline) and each drive's state, media and other error counts,
  predicted failures, SMART alert flag and temperature. Dell doesn't publish it
  in apt: download "PERCCLI" for Linux from dell.com/support, then
  `tar xzf PERCCLI_*.tar.gz && sudo dpkg -i $(find . -name 'perccli_*.deb' | head -1)`.
  If the download only has an `.rpm`: `sudo apt-get install -y rpm2cpio cpio && rpm2cpio perccli-*.rpm | (cd / && sudo cpio -idm)`.
- **`smartctl`** (smartmontools, installed by the script) for SMART data of
  every drive, including ones behind the PERC (`-d megaraid,N`): pass/fail,
  reallocated and pending sectors, power-on hours.

Drives the check has seen before but can't find any more are reported as
missing (a failed drive behind a RAID controller can just disappear). After
replacing one, run `sudo python3 /usr/local/lib/serverperf/serverstat.py --forget-drives`.

Alerts (Windows pop-ups) are raised for a degraded or offline volume, a failed,
missing or rebuilding drive, one predicted to fail or with pending sectors, a
controller or battery problem, a drive over 50 °C (60 °C critical) for 5
minutes, and a health check that stopped running. If you saved your own
`alerts.json` earlier, run `serverstat.py --alert-rules` after deleting it to see
the new default rules, or add them to yours. Check by hand any time with
`sudo python3 /usr/local/lib/serverperf/serverstat.py --health`.

## Services and updates

Each reading also has a `system` part: failed systemd services (checked every
30 s), pending apt updates and how many are security fixes (counted with
Ubuntu's own `apt-check` whenever the package lists change), and whether a
restart is needed to finish updates. Alerts: a failed service after a minute,
security updates waiting for a day, and a pending restart for a day. The
desktop app shows a "Services and updates" card, the console a `SYSTEM` line.

### Server controls and the admin helper

Failed services on the card get **Restart** and **Logs** buttons, and
**All services** opens a list of every service with Start, Stop, Restart and
Logs (stop and restart ask first; ssh can't be stopped from the app).

Anything that needs root goes through one small helper,
`/usr/local/lib/serverperf/serverperf-admin` (owned by root). `install.sh`
installs it and adds `/etc/sudoers.d/serverperf`, which lets your user run
that one file with sudo and no password, and nothing else. The helper checks
every argument and only does these things: start, stop or restart a service,
read a service's logs, refresh and install apt updates, clear the apt cache,
restart or shut down the server, and list the biggest folders under a path.

**Install updates** on the card opens the Updates window: the packages
waiting (security ones first), then one click runs `apt-get update` and
`apt-get upgrade` on the server with apt's output live in the window. If the
updates need a restart, it offers one (in 1 minute, with a Cancel button).
Closing the window or losing the connection doesn't stop an install halfway;
the full output is also kept in `/var/log/serverperf-admin.log`.

**Power** (in the server name menu at the top) restarts or shuts the server
down over SSH, 1 minute later with a Cancel button. Its iDRAC part talks to the
Dell iDRAC directly from your PC over Redfish, so it works when the server is
off or frozen: check the power state, power on, graceful shutdown, force
restart and force off (the last two ask first). The IPMI service reports the
iDRAC's address, so the app fills it in. iDRAC8 needs firmware 2.40 or newer
for Redfish.

The **>_** button next to the server name opens an SSH terminal to the
server (Windows Terminal if you have it, otherwise a console window); the
Instances tab has a **Shell** button for each running VM or container.

**Housekeeping** (same menu) frees space: clean the apt cache and unused
packages, and trim the system logs to a size you pick. It lists every Incus
snapshot with its age (tick them, or "Select older than 30 days", then
Delete selected), and shows the 30 biggest folders under a path, with a click
to look inside one. All of these ask first.

**Server tools** (same menu) lists everything the app can use, grouped by
topic, and installs what you pick through the same root helper
(`serverperf-admin install-tool`). Choices that don't fit the hardware are
greyed out with the reason. On first connect the app asks once if something
useful is missing ("Don't ask again" remembers per server).

| Topic | Choices | How it installs |
|---|---|---|
| VMs and containers | Incus, LXD, Docker, Podman (any mix) | apt (LXD: snap); adds you to the group and runs a minimal init if nothing is set up |
| Disk and RAID health | smartmontools; Dell PERCCLI or Broadcom StorCLI when a MegaRAID/PERC card is present | apt; PERCCLI 7.2313 downloaded from dl.dell.com and checked against a fixed SHA-512; StorCLI by hand (Broadcom's license page) |
| GPU | NVIDIA driver (only with an NVIDIA card) | `ubuntu-drivers install`, then a restart |
| Fans and power | ipmitool (only with a BMC / iDRAC) | apt; then run the server update once |

The Instances tab shows Incus, LXD, Docker and Podman side by side.

**Backups tab.** Lists every backup job the server script can find, whatever
tool runs it: systemd timers, `/etc/crontab`, `/etc/cron.d`, the cron.daily /
weekly / monthly folders and your own crontab, when the job's name or command
mentions a backup tool (restic, borg, borgmatic, kopia, rsnapshot, rsync,
rclone, duplicati, duplicity, timeshift, sanoid/syncoid, zfs send, incus
export, ...), plus Incus/LXD instances with automatic snapshots
(`snapshots.schedule`). Each card shows the schedule, last run, how long it
took, next run and whether it failed. Timer jobs have **Run now** (through the
root helper, which only starts timer-run units that look like backups) and
**Logs**. Cron jobs show their last start from the journal.

**Backup controls.** Timer jobs: Stop, Pause/Resume schedule, Change schedule
(saved as a drop-in, `TIMER.d/serverperf-schedule.conf`; delete it to go back).
**New backup job** asks what to back up:

- *Folders on the server*: an rsync job (`serverperf-backup-NAME.service` +
  `.timer`, mirror or keep mode) written by the root helper. Remove job deletes
  only the job, never the copied files.
- *Folders on this PC*: [restic](https://restic.net) sends them to a folder
  on the server over SFTP with your SSH key, encrypted and versioned (only
  changes are sent). The app downloads the latest restic for Windows into
  `%USERPROFILE%\serverperf\bin` (checked against its SHA256SUMS), makes the
  server folder through the helper (`user-dir`, owned by you), creates the
  repository with a random password (kept DPAPI-encrypted; **Show password**
  to save a copy, you need it to restore if the PC dies), and adds a Windows
  Task Scheduler task `ServerPerf\PC backup - NAME` that runs
  `ServerPerfApp.exe --pc-backup NAME` (runs while you're logged in, catches up
  after sleep). Keep rules: last 3 plus N daily / weekly / monthly; space is
  freed weekly. **Restore files...** restores any kept version, or one folder
  of it, to a folder on the PC. Status and log: `pc-backup-NAME.status.json`
  and `.log` in `%USERPROFILE%\serverperf`.

**Backup order.** PC backups run one after another instead of each at its
own time, so jobs that share a restic repository (or a disk) never fight over
its lock. The Backups tab shows them as a row of tiles that run left to right:
drag a tile to move it, click the arrow between two tiles to wait N minutes
between them, and use a tile's **⋯** menu to run just that one, skip it for
now, or take it out of the order (back to its own schedule). One Task
Scheduler task, `ServerPerf\Backup order - SERVER`, runs
`ServerPerfApp.exe --backup-order SERVER` at the order's start time; a failed
step doesn't stop the ones after it. Existing PC jobs are moved into the order
the first time the tab opens (earliest start time wins; their own tasks are
removed). Server timer jobs can be added with **+ Add**: their own timer is
paused and the PC starts them in turn (root helper `backup-run`) and waits for
them to finish, so they then only run when the PC is on. Taking one out turns
its timer back on. Order and status: `backup-order.json` and
`backup-order-SERVER.status.json` / `.log` in `%USERPROFILE%\serverperf`.

**Progress while a backup runs.** The running job's card shows a progress box,
updated every 3 seconds while the Backups tab is open. PC backups show restic's
own percent, files and data done, speed, time left and the current file.
Server jobs show data read and written so far, speed and the current file
(root helper `backup-progress UNIT`, from the job's cgroup and `/proc`); their
percent and time left are an estimate from how long past successful runs took,
since an arbitrary script can't say how much is left.

Automatic snapshots: **Edit** per instance (how often, keep for, also while
stopped) and **Add automatic snapshots...**.

iDRAC security: its password can power the server on and off, so treat it like
root's. Make a separate iDRAC user with Operator rights for the app. If you
tick Remember, the password is saved in `%USERPROFILE%\serverperf\idrac.json`,
encrypted with Windows DPAPI so only your Windows account on that PC can read
it. The iDRAC's self-signed certificate is accepted the first time and
remembered; if it changes, the app won't send the password (Forget resets it).

The tradeoff: anyone who can log in as your user (for example with your SSH
key) can do those things without your sudo password. They can't get a root
shell or run anything else through it. To leave the controls out, install with
`--no-controls`; `--uninstall` removes the helper and the sudo rule too.

## Files tab

Browse the server's folders in the desktop app and copy files both ways.

- **Copying** goes through the same SSH key login as everything else, as one tar
  stream: Windows' own `tar.exe` on the PC (Windows 10 1803 or later) and
  `serverstat.py --recv` / `--send` on the server. Each copy shows percent, data
  done, speed and time left, and can be cancelled (what was copied stays).
  **Upload files...**, **Upload folder...**, or drag files and folders in from
  Explorer (drop on a folder row to upload into it). **Download...** asks for a
  folder on the PC (remembered). Double-click a file to copy it to a temp folder
  and open it with its Windows program.
- **Move...** (or F6, or right-click) opens a window to pick another folder on
  the server. On the same disk it's instant. To another disk it copies first,
  with progress and Cancel, and removes the original only once the copy is
  complete, so stopping halfway loses nothing. Moving never replaces anything:
  names already taken in that folder stay where they are.
- **New folder, Move, Rename, Delete** run as your own login (`serverstat.py --files`,
  request as JSON on stdin so odd names never pass through a shell). Delete
  confirms with the file count and size; top-level and system folders, your
  home, `~/.ssh` and `~/serverperf` are refused whatever the permissions say.
- **Root-only folders** can be listed read-only through the helper
  (`serverperf-admin ls PATH`); nothing in them can be changed or copied.
- **What's using space** shows the biggest folders in the current folder with
  bars (helper `du`, as root; falls back to counting as you).

## Network

The **Network** tab (desktop app and web dashboard; `serverperf -Network` in
the console) shows who the server is talking to, live every 3 seconds:

- **Interfaces**: every card, bridge and VM tap with its address, link speed
  and current speed.
- **By program**: which programs (and VMs/containers) are using the network.
- **Listening**: the ports open for incoming connections, and which program
  owns each.
- **Connections**: every open connection, incoming or outgoing, with the other
  end's address and name (reverse DNS, or the instance name for a VM), port,
  program and speed. SSH sessions, and the app's own connection, are marked.
- **VMs and containers**: connections that VMs and containers make *through*
  the server (read from the kernel's connection tracking).

It only runs while the tab is open (`serverstat.py --network --stream`). With
server controls set up it reads through the admin helper (`serverperf-admin
net-watch`, read-only), which is what lets it name programs run by other users
and see VM traffic. VM connections need the `conntrack` tool (the tab offers to
install it), and their speeds need the kernel's per-connection byte counting
(`net.netfilter.nf_conntrack_acct`), which the desktop app can turn on.

**The Network total** on the Overview and in History counts only the physical
network cards. A VM's traffic crosses its tap, the bridge (`incusbr0`) *and*
the physical card, so adding them all up counted the same bytes two or three
times, and a VM's upload even showed up as download on the bridge. Bridges and
taps are still listed, just left out of the total. (Older history keeps the
old totals.)

## Security: firewall, open ports, SSH logins

The server menu's **Security** window (and the web dashboard's Security tab,
read-only) shows:

- **SSH logins**: sshd's real settings (from `sshd -T`) for password logins,
  root logins, empty passwords, key logins, tries per connection and X11
  forwarding, plus how many keys you have, where your last key login came
  from and how many failed logins there were in the last 24 hours.
- **Firewall**: whether ufw is on, its defaults, and every rule. Rules for the
  Incus bridge (`allow in on incusbr0`, `route allow ...incusbr0`) are shown as
  VM/container network rules, never as problems. Allow rules for ports nothing
  listens on are marked as possible left-overs.
- **Open ports**: every listening port with its program and address, and what
  the firewall does with it. Ports reachable from the network with no rule (or
  no firewall), databases/SMB/RDP/Docker API and similar ports open to
  everyone, and Docker-published ports (which skip ufw) are flagged. Ports only
  the server itself or its VMs/containers can reach are listed separately.

Each SSH setting has a **Fix** button. Changes go into one file,
`/etc/ssh/sshd_config.d/01-serverperf.conf`, through the admin helper
(`serverperf-admin ssh-set ID on|off`), and are made safely:

1. `sshd -t` checks the new config first; if it fails, nothing changes.
2. Turning off password logins is refused unless your user has a key in
   `authorized_keys` *and* a key login for your user shows in the last 30 days
   of logs.
3. Before sshd reloads, a 3-minute systemd timer is started that puts the old
   file back. The app then logs in again over a brand-new SSH connection and
   calls `ssh-confirm`, which cancels the timer. If that login fails, the
   server undoes the change by itself.

**Undo** removes one of ServerPerf's lines again, **Remove all** deletes the
file. By hand: `sudo rm /etc/ssh/sshd_config.d/01-serverperf.conf && sudo systemctl reload ssh`.
The firewall view doesn't change ufw; to turn ufw on without cutting off SSH,
run `sudo ufw allow OpenSSH` and then `sudo ufw enable`.

## Fans and power (IPMI)

On servers with a BMC (Dell iDRAC and most rack/tower servers),
`server/install.sh` loads the `ipmi_devintf` and `ipmi_si` kernel modules,
installs `ipmitool`, and starts a small root service (`serverperf-ipmi`) that
reads the BMC's sensors every 20 seconds into `/var/lib/serverperf/ipmi.json`:
fan speeds, power draw (`Pwr Consumption`, or `ipmitool dcmi power reading`),
inlet/exhaust and other board temperatures, voltages and currents. Alerts use
the BMC's own thresholds: anything the iDRAC marks non-critical is a warning,
critical or non-recoverable is critical. Read it by hand with
`sudo python3 /usr/local/lib/serverperf/serverstat.py --ipmi`. Skip it with
`--no-ipmi`.

The same service reads the power supplies (`ipmitool sdr type "Power Supply"`).
Dell's iDRAC keeps those sensors at "ok" even with a power cord pulled, so the
state comes from their event text: a supply that has lost AC power, failed or
is missing raises a warning (critical for a failure), and so does losing power
supply redundancy.

## UPS (battery backup) and safe shutdown

ServerPerf reads a UPS through [Network UPS Tools](https://networkupstools.org/)
(NUT), which knows nearly every USB UPS (APC, CyberPower, Eaton, Tripp Lite and
more). Plug the UPS's USB cable into the server, then press **Set up UPS** in the
desktop app's Settings (or run `sudo /usr/local/lib/serverperf/serverperf-admin ups-setup`).
That installs NUT, finds the UPS with `nut-scanner`, and writes a standalone NUT
setup that only listens on the server itself. A NUT setup you made by hand is
left alone and simply read.

- **Readings:** battery %, runtime left, load and watts, input voltage, status,
  on the Overview, in History, in the console and on the web page. Any user can
  read them with `upsc`, so nothing here needs root.
- **Alerts:** on battery (power outage), battery low, battery needs replacing,
  overload, and lost contact with the UPS. On Discord they come under "Power",
  with a "Power is back" message when mains returns.
- **Safe shutdown:** when the battery reaches the limit you set (30% or 5 min
  left by default), NUT's `upsmon` runs `serverperf-admin ups-shutdown`: it posts
  to Discord, stops every running VM and container cleanly in parallel (90 s
  each by default, then forced), and powers the server off. NUT then switches
  the UPS output off, so the server starts again when mains power returns, if
  "AC Power Recovery" is On in the iDRAC or BIOS. The limits are written into
  `/etc/nut/ups.conf` as `override.battery.charge.low` / `runtime.low` with
  `ignorelb`, and the plan into `/etc/serverperf/ups.json`.
  **What would happen?** in Settings lists what a shutdown would stop right now
  without doing anything (`serverperf-admin ups-shutdown --dry-run`).

## SSH login watch

The Overview (app, console and web dashboard) has an **SSH logins** card: who
logged in over SSH in the last 7 days, grouped by user and address (the app
itself logs in often, so each address is one row with a count), and failed
tries in the last 24 hours by address, with the user names they tried.

The recorder service reads sshd's lines from the system journal every 15 s and
keeps `~/serverperf/logins.json`. Two alerts come from it (Settings > Alerts,
Discord category "SSH logins", and the Mute button all work as for any alert):

- **SSH login from a new address**: the first time a user name logs in from an
  address it never used before. It stays up for an hour, then clears on its own.
  Addresses already in the journal when login watch first runs count as known,
  so installing it doesn't alert about your own PC.
- **Failed SSH logins**: 20 or more failed tries in 10 minutes (change the
  number in Settings). One alert per burst, with the counts and the busiest
  address, not one per try; it clears once the tries die down.

Known user/address pairs are kept in `~/serverperf/logins-state.json`; delete
that file to start over. `python3 ~/serverperf/serverstat.py --logins` prints
what the journal holds right now. The recorder gets journal access through
`SupplementaryGroups=systemd-journal` in its unit; on older installs it falls
back to the admin helper's read-only `ssh-log` action.

## Web dashboard (any browser)

The server also serves a read-only dashboard you can open in any browser on your
home network: Linux, Mac, a phone or Windows. It shows the live readings (CPU,
GPU, memory, temperatures, disks, network, fans and power, RAID health, services
and updates), the history charts, VMs and containers, and backups. It doesn't
change anything on the server.

`install.sh` sets it up as the `serverperf-web` service and asks you to choose a
password the first time. At the end it prints the address, for example
`http://192.168.1.50:8765/`.

- **Home network only.** It listens only on the server's home-network address and
  refuses browsers that aren't on a private (LAN) address. If `ufw` is on,
  `install.sh` opens the port to home-network addresses only. Don't forward the
  port on your router; to use it away from home, use a VPN (WireGuard, Tailscale).
- **Login.** One password, stored hashed (PBKDF2) in `~/serverperf/web.json`.
  A login lasts 30 days on that browser. Five wrong passwords lock that address
  out for a minute, doubling each time. The page is plain HTTP, which is fine on
  your own LAN but means the password crosses the network unencrypted.
- **Change the password** (signs every browser out):
  `python3 ~/serverperf/serverperf-web.py --set-password` (no restart needed).
- **Other port:** run install.sh with `--web-port 9000`, or
  `python3 ~/serverperf/serverperf-web.py --save --port 9000` then
  `sudo systemctl restart serverperf-web`.
- **Turn it off:** run install.sh with `--no-web`.
- It only takes readings while a browser has it open, so it costs nothing when idle.

### On your phone

![The web dashboard on a phone](docs/screenshots/web-phone.png)

On a phone the tabs move to a bar along the bottom, tables turn into stacked rows,
and buttons are big enough to tap. It stops taking readings while the page is in
the background, so it doesn't drain the battery or keep the server busy.

**Add it to your home screen** so it opens like an app, full screen, with its own icon:

- **iPhone / iPad (Safari):** tap Share, then **Add to Home Screen**. This works on
  the plain `http://` address. You sign in once inside the home-screen app.
- **Android (Chrome):** menu (⋮), then **Add to Home screen**. On the plain
  `http://` address this makes a shortcut that opens in a Chrome tab. For a real
  installed app (full screen, an **Install** button, and a "can't reach the server"
  page when you're away from home), Chrome needs HTTPS; see below.

**Optional HTTPS.** Browsers only treat a site as a full app over HTTPS, and they
need a certificate they trust, so a self-made certificate won't do. If you use
Tailscale, it can make a real certificate for the server's `*.ts.net` name (turn
on HTTPS certificates in the Tailscale admin console first):

```bash
sudo tailscale cert --cert-file ~/serverperf/tls.crt --key-file ~/serverperf/tls.key yourserver.your-tailnet.ts.net
sudo chown $USER ~/serverperf/tls.crt ~/serverperf/tls.key
python3 ~/serverperf/serverperf-web.py --save --bind 0.0.0.0 --tls-cert ~/serverperf/tls.crt --tls-key ~/serverperf/tls.key --tls-host yourserver.your-tailnet.ts.net
sudo systemctl restart serverperf-web
```

Then open `https://yourserver.your-tailnet.ts.net:8765/` on the phone (with
Tailscale on). Any other certificate your devices trust works the same way.
Tailscale certificates last 90 days: run the `tailscale cert` line again to renew
(the dashboard picks up the new one within an hour). Go back to plain HTTP with
`python3 ~/serverperf/serverperf-web.py --save --no-tls` and restart it.

## Desktop app

`ServerPerfApp.exe` is a small Windows app that sits in the tray. The install line
above downloads it to `$HOME\serverperf`, adds "ServerPerf" to the Start menu, puts a
ServerPerf icon on your Desktop (add `-NoDesktopIcon` to skip or remove it) and
starts it (add `-NoApp` to skip the app). It needs nothing else: .NET Framework 4.8 is
part of Windows 10 and 11. It uses the same server as the console view
(`server.txt`) and the same SSH key login, and both can run at the same time.

- **Live** tab: CPU (with per-core bars), memory and swap, GPUs, each disk, network
  and disk I/O, and temperatures, with charts of the last 10 minutes.
- **History** tab: charts for the last 1h, 6h, 24h, 7d, 30d or 1y from the recorder,
  with min, average and max, and the alerts logged in that period.
- **Several servers**: click the server name in the title bar to switch, add or
  remove servers (kept in `server.txt`, one per line; the first is also the
  console's default). The others are watched in the background: their alerts
  pop up, show under the title (click one to switch) and colour the tray icon.
- **Settings** tab: alert limits (saved on the server in `alerts.json`, so the
  console and recorder use them too), the refresh rate, size units and
  12/24-hour clock (see Units and time above), and which disks and
  temperature sensors the app shows (saved on this PC in `app-settings.json`).
- **Instances** tab: each running Incus container or VM and Docker container,
  with its CPU (live chart), memory, network, disk and IP, the stopped ones listed
  together, and per-instance CPU and memory history.
  Buttons on each one start, stop or restart it (stop and restart ask
  first; a stop that hangs offers a force stop) and **Shell** opens a terminal
  inside it (Windows Terminal if installed). **Snapshots** (Incus) lists its
  snapshots with Take snapshot now, Restore and Delete, and marks each as
  automatic, by hand or before-restore, with when Incus will delete it.
  Snapshots you take by hand are never expired by the schedule. **Take
  snapshot now** asks for a name (like `before-update`), and **Rename / keep**
  renames any snapshot; on an automatic one it can also clear its expiry so
  Incus keeps it until you delete it (renaming alone never changes that). Its
  **Change schedule...** button (also **More > Automatic snapshots...**) sets
  how often Incus snapshots the instance and how long it keeps each one; the
  card shows the schedule and the age of the newest snapshot.
  **Roll back to last snapshot** (in the Snapshots window, or on the **More**
  menu) undoes everything since the newest snapshot in one step. Restore warns
  that later changes are lost and offers to snapshot the current state first. On
  ZFS storage Incus can only restore the newest snapshot, so the app says which
  newer ones are in the way and doesn't offer the save-first step.
- **New VM or container** (on the Instances tab) creates an Incus instance:
  pick a preset or type any image (like `images:debian/12`), container or VM,
  name, CPU, memory, disk size and storage pool, and watch it launch. The
  **Ubuntu 24.04 Desktop** preset makes a VM from `images:ubuntu/24.04/desktop`,
  then installs xrdp inside it and creates the desktop user you pick (the
  password goes over SSH on stdin, never on a command line). Such VMs get a
  **Desktop** button: it opens an SSH tunnel from your PC to the VM's port 3389
  and starts Windows Remote Desktop (mstsc) on it, so nothing extra is opened on
  your network. The tunnel closes when Remote Desktop does. A running VM without
  remote desktop gets **Set up desktop**, which runs the same setup (also the
  way to retry one that failed). The setup first waits up to 3 minutes for the
  VM's network, and if it never works it prints the VM's addresses, routes and
  DNS servers so you can see why.
- **Windows VMs**: tick **This VM runs Windows** in Set up desktop (it's ticked
  already when the VM is marked as Windows). Nothing is installed: if the incus
  agent runs inside Windows, the setup turns on Windows' own Remote Desktop and
  its firewall rule; otherwise it says where to switch it on in Windows
  (Settings > System > Remote Desktop, Pro/Enterprise/Education only). You type
  the Windows user (or Microsoft account e-mail) to sign in as; the password is
  asked by Remote Desktop. A VM without the agent reports no address to Incus,
  so the app finds it in the bridge's DHCP leases instead.
  Without the agent a VM also reports no CPU, memory or process numbers (the
  Windows incus agent doesn't report them either), so for such VMs the server
  shows its QEMU process's CPU time and resident memory instead, marked
  "no agent inside" on the card.
- **Install agent** appears on a running VM that lacks one. On a Linux VM it
  checks for the incus agent and, when it's missing, shows the one line to
  paste in a terminal inside the VM (the agent can't be put in from outside):
  it mounts the agent share Incus gives every VM and runs its `install.sh`.
  After that the card has the VM's own numbers and the Shell button appears.
  On a Windows VM it sets up the **ServerPerf reporter**: a small background
  task (Task Scheduler, runs as SYSTEM at startup) that answers
  `http://VM-IP:47391/` with Windows' own memory in use, process count and
  disk use. The firewall rule only lets the local subnet in. When an incus
  agent answers inside Windows, the reporter is installed through it;
  otherwise the window shows a PowerShell script to paste into an
  administrator PowerShell inside Windows (open it with the Desktop button,
  which shares the clipboard). It also attaches the incus agent's drive;
  after the VM's next restart the same script installs the Windows incus
  agent from it too. Check again repeats the check. Server side:
  `serverstat.py --agent-setup NAME`.
- **More** on each instance: Settings, Force stop, Rename (stopped Incus
  instances), and Delete (stopped only; you type the name to confirm, and its
  snapshots go too).
- **Settings** (••• > Settings) on an Incus or LXD container or VM:
  - *Start and stop with the server*: always, never, or only if it was running
    before (Incus's default, which is why everything comes back after a
    reboot); start order, wait before the next one, stop order and how long it
    gets to shut down before it is forced off.
  - *CPU and memory*: cores (a count or which cores), memory (size or % of the
    server); containers also get CPU share, CPU priority, swap, hard or soft
    memory limit and a process limit.
  - *Main disk*: size (grow only) and read/write speed limits.
  - *Network adapters*: add, remove or move each adapter between Incus
    networks, a server bridge, or a physical port (macvlan: its own address
    from your router, but the server can't reach it that way); fixed IPv4
    (Incus networks), MAC address, download and upload limits.
  - *Extra drives*: attach an Incus storage volume, a new volume, or a server
    folder, at a folder inside, optionally read-only.
  - *Devices from the server*: USB devices, GPUs, and (VMs) other PCI cards.
    Cards the server itself needs (RAID, SATA, bridges) aren't offered.
  - *VM firmware*: Secure Boot and a TPM 2.0 chip; *Safety*: delete
    protection and the automatic snapshot schedule.
  Save first shows the exact list of changes and what needs a restart, then
  writes them all at once (all or nothing). Docker and Podman containers get
  restart policy, CPUs and memory. Server side:
  `serverstat.py --instance-config NAME` and `--instance-apply NAME` (JSON on
  stdin), run as your user like the other instance controls.
- **Remote desktop size** in Settings: full screen at your monitor's
  resolution (default), a window that fills the screen, or 1920 × 1080 /
  2560 × 1440. Ctrl+Alt+Break switches full screen on and off in Remote Desktop.
- **Copy, paste and the Windows key** in Remote Desktop: the Desktop button's
  connection shares the clipboard both ways and sends the Windows key, Alt+Tab
  and other combos to the VM whenever its window is active (not only in full
  screen). Click outside the window, or press Ctrl+Alt+Home in full screen, to
  get your PC's keys back.
- **VGA console viewer** (virt-viewer, `incus console --type=vga`): copy and
  paste there needs the SPICE agent inside the VM. Linux VMs set up by the app
  get `spice-vdagent`; on others run `sudo apt install spice-vdagent` and log
  in again. In a Windows VM, run
  [`server/vm-tools/win-clipboard.ps1`](server/vm-tools/win-clipboard.ps1) in
  an Admin PowerShell. Remote Desktop is the better way in for day-to-day use;
  the console is for setup and when the network inside the VM is down.
- Buttons have a visible fill and border; the main action is blue and
  destructive ones (delete, force off) are red. Menus, drop-down lists, check
  boxes and radio buttons are dark too. The cards don't redraw while a menu is
  open or a mouse button is held, so menus stay put and clicks aren't lost.
- All pop-up windows and questions use the same dark title bar and border as
  the main window. These run as your user through
  `serverstat.py --instance ACTION NAME`, which the incus-admin or docker group
  already allows.
- **Services and updates** card on the Overview: failed services (hover for the
  command to inspect one), pending and security updates, restart needed.
- **Fans and power** card on the Overview (power chart, fan speeds, iDRAC
  temperatures), and Power draw, Fans and iDRAC temperature charts on History.
- **Disk health** card on the Overview: RAID volumes, cache battery and each drive
  (hover a drive for its serial, error counts and age). Drive temperatures are
  charted on the History tab.
- **Alerts** show in red and yellow under the title, the tray icon turns yellow
  or red, and Windows shows a notification when an alert starts, turns critical
  or clears.
- It starts with Windows, quietly in the tray, so alerts keep coming after a
  restart. The install line sets that up (add `-NoStartup` to skip it); turn it
  on or off in the Settings tab or the tray menu.
- Closing the window keeps it in the tray. Right-click the tray icon to change
  the server, turn notifications off, start it with Windows, or quit.

To build it yourself: `dotnet build desktop/ServerPerfApp -c Release` on Windows
with the .NET SDK installed.
