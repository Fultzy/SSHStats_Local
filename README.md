# ServerPerf

Live health dashboard for an Ubuntu server, viewed from a Windows console over SSH.
Nothing runs on the server between sessions: the Windows side starts the collector
over SSH, and it stops when you close the window.

Tracks CPU (total, per core, frequency, load), CPU and other sensor temperatures,
memory and swap, NVIDIA GPUs (through `nvidia-smi`) and AMD GPUs (through the
`amdgpu` driver), each mounted disk's used and free space, disk I/O and network rates.

## Files

- `server/serverstat.py` runs on Ubuntu. Python 3 standard library only.
- `windows/serverperf.ps1` is the live console viewer.
- `windows/serverperf.cmd` launches it without changing the PowerShell execution policy.

## Server setup (Ubuntu)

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

## Windows setup

1. Windows 10 and 11 include the OpenSSH client. Check with `ssh -V` in a terminal.
   If it is missing: Settings > System > Optional features > Add "OpenSSH Client".
2. Recommended: set up key login so you are not asked for a password each time.
   ```
   ssh-keygen -t ed25519
   type $env:USERPROFILE\.ssh\id_ed25519.pub | ssh you@server "mkdir -p ~/.ssh && cat >> ~/.ssh/authorized_keys"
   ```
   A password prompt also works; you just type it at each connect.
3. Put the `windows` folder anywhere, for example `C:\Tools\serverperf`.

## Usage

```
serverperf.cmd you@server
serverperf.cmd you@server -Interval 1
serverperf.cmd you@server -Port 2222 -RemoteScript /opt/serverperf/serverstat.py
```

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
