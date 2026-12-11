#!/bin/bash
# Install or update the ServerPerf collector and its history recorder on this
# Ubuntu server. Run it as your normal user (it asks for sudo once, to add
# the systemd service). Run it again any time to update.
#
#   curl -fsSL https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/server/install.sh | bash
#
# From Windows PowerShell, in one line:
#   ssh -t you@server "curl -fsSL https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/server/install.sh | bash"
#
# Options (after "bash -s --"):  --branch NAME   --commit SHA   --no-recorder   --no-health   --no-ipmi   --no-controls
#                                --no-web   --web-port N   --web-password (set a new one)   --no-discord-bot
#                                --discord-bot-setup (paste a Discord bot token now)   --uninstall
#
# The desktop app's Update button runs this through the root helper
# (serverperf-admin self-update), as root with SP_AS_USER set to your user:
# then nothing asks for a password, files in your home are still written as
# you, and the options you installed with last time are kept.
set -euo pipefail

BRANCH=main
RECORDER=1
HEALTH=1
IPMI=1
CONTROLS=1
WEB=1
WEB_PORT=
WEB_NEWPW=0
DBOT=1
DBOT_SETUP=0
UNINSTALL=0
COMMIT_ARG=
OPTS=()
while [ $# -gt 0 ]; do
    case "$1" in
        --branch) BRANCH="$2"; shift 2 ;;
        --commit) COMMIT_ARG="$2"; shift 2 ;;
        --no-recorder) RECORDER=0; OPTS+=("--no-recorder"); shift ;;
        --no-health) HEALTH=0; OPTS+=("--no-health"); shift ;;
        --no-ipmi) IPMI=0; OPTS+=("--no-ipmi"); shift ;;
        --no-controls) CONTROLS=0; OPTS+=("--no-controls"); shift ;;
        --no-web) WEB=0; OPTS+=("--no-web"); shift ;;
        --web-port) WEB_PORT="$2"; shift 2 ;;
        --web-password) WEB_NEWPW=1; shift ;;
        --no-discord-bot) DBOT=0; OPTS+=("--no-discord-bot"); shift ;;
        --discord-bot-setup) DBOT_SETUP=1; shift ;;
        --uninstall) UNINSTALL=1; shift ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
done

# Root mode (from the app's Update button, through the helper): act for SP_AS_USER.
NONINTERACTIVE=0
if [ "$(id -u)" = 0 ] && [ -n "${SP_AS_USER:-}" ]; then
    ME="$SP_AS_USER"
    HOME="$(getent passwd "$ME" | cut -d: -f6)"
    if [ -z "$HOME" ] || [ "$ME" = root ]; then echo "unknown user: $ME" >&2; exit 2; fi
    USER="$ME"
    export HOME USER
    NONINTERACTIVE=1
    PATH="$PATH:/usr/local/sbin:/usr/sbin:/sbin"
    sudo() { "$@"; }
    asme() { runuser -u "$ME" -- "$@"; }
    cd "$HOME"
else
    ME="$(id -un)"
    asme() { "$@"; }
fi

# Pin everything to one commit, so the files all match and GitHub's raw cache
# (a few minutes behind right after a merge) can't hand out old copies.
COMMIT=""
if [[ "$COMMIT_ARG" =~ ^[0-9a-f]{40}$ ]]; then
    COMMIT="$COMMIT_ARG"
elif [[ "$BRANCH" =~ ^[0-9a-f]{40}$ ]]; then
    COMMIT="$BRANCH"
else
    COMMIT="$(curl -fsSL -H 'Accept: application/vnd.github.sha' "https://api.github.com/repos/Fultzy/SSHStats_Local/commits/$BRANCH" 2>/dev/null || true)"
    [[ "$COMMIT" =~ ^[0-9a-f]{40}$ ]] || COMMIT=""
fi
REF="${COMMIT:-$BRANCH}"

DIR="$HOME/serverperf"
UNIT=/etc/systemd/system/serverperf-recorder.service
HUNIT=/etc/systemd/system/serverperf-health.service
HTIMER=/etc/systemd/system/serverperf-health.timer
HLIB=/usr/local/lib/serverperf
IUNIT=/etc/systemd/system/serverperf-ipmi.service
URL="https://raw.githubusercontent.com/Fultzy/SSHStats_Local/$REF/server/serverstat.py"
ADMIN_URL="https://raw.githubusercontent.com/Fultzy/SSHStats_Local/$REF/server/serverperf-admin"
RAW="https://raw.githubusercontent.com/Fultzy/SSHStats_Local/$REF/server"
WUNIT=/etc/systemd/system/serverperf-web.service
DUNIT=/etc/systemd/system/serverperf-discord.service
SUDOERS=/etc/sudoers.d/serverperf

# Files in your home are always written as you (asme), also in root mode.
fetch() {
    if command -v curl >/dev/null; then asme curl -fsSL "$1" -o "$2"; else asme wget -qO "$2" "$1"; fi
}

if [ "$UNINSTALL" = 1 ]; then
    sudo systemctl disable --now serverperf-recorder.service serverperf-health.timer serverperf-ipmi.service serverperf-web.service serverperf-discord.service 2>/dev/null || true
    sudo rm -f "$DUNIT" "$WUNIT" "$UNIT" "$HUNIT" "$HTIMER" "$IUNIT" /etc/modules-load.d/serverperf-ipmi.conf "$SUDOERS"
    sudo rm -rf "$HLIB" /var/lib/serverperf
    # A UPS set up from the app keeps working: low battery now just powers off.
    if sudo grep -qs "Written by ServerPerf" /etc/nut/upsmon.conf; then
        sudo sed -i 's|^SHUTDOWNCMD .*|SHUTDOWNCMD "/sbin/shutdown -h +0"|' /etc/nut/upsmon.conf
        sudo systemctl restart nut-monitor.service 2>/dev/null || true
    fi
    sudo systemctl daemon-reload
    echo "Services, admin helper and sudo rule removed. Recorder removed. History is still in $DIR/history.db (delete it if you like)."
    exit 0
fi

# The collector is Python 3. Ubuntu has it, but a minimal install may not.
if ! command -v python3 >/dev/null; then
    if command -v apt-get >/dev/null; then
        echo "Installing Python 3 (needs sudo)"
        export DEBIAN_FRONTEND=noninteractive
        sudo apt-get install -y python3 >/dev/null 2>&1 || { sudo apt-get update -qq && sudo apt-get install -y python3 >/dev/null; } || true
    fi
    if ! command -v python3 >/dev/null; then
        echo "ServerPerf needs Python 3. Install it (sudo apt-get install python3) and run this again." >&2
        exit 1
    fi
fi

asme mkdir -p "$DIR"
echo "Downloading serverstat.py ($BRANCH${COMMIT:+, commit ${COMMIT:0:7}})"
fetch "$URL" "$DIR/serverstat.py.new"
asme mv "$DIR/serverstat.py.new" "$DIR/serverstat.py"
asme python3 "$DIR/serverstat.py" --text >/dev/null
echo "Collector OK: $DIR/serverstat.py"

if [ "$RECORDER" = 1 ]; then
    PY="$(command -v python3)"
    echo "Installing the history recorder service (needs sudo)"
    sudo tee "$UNIT" >/dev/null <<UNITEOF
[Unit]
Description=ServerPerf history recorder and alerts
# After the network, so at shutdown it stops (and can tell Discord) before the network goes.
After=local-fs.target network-online.target
Wants=network-online.target

[Service]
User=$ME
# Read access to the system journal, for the SSH login watch (sshd's lines).
SupplementaryGroups=systemd-journal
ExecStart=$PY $DIR/serverstat.py --record
Restart=always
RestartSec=10
Nice=10

[Install]
WantedBy=multi-user.target
UNITEOF
    sudo systemctl daemon-reload
    sudo systemctl enable serverperf-recorder.service >/dev/null 2>&1
    sudo systemctl restart serverperf-recorder.service
    sleep 2
    if systemctl is-active --quiet serverperf-recorder.service; then
        echo "Recorder running: one sample every 15 s into $DIR/history.db"
    else
        echo "Recorder did not start. Check: journalctl -u serverperf-recorder -n 30" >&2
        exit 1
    fi
fi
if [ "$HEALTH" = 1 ]; then
    # Disk and RAID health needs root, so a small root timer checks every
    # 5 minutes and leaves the result in /var/lib/serverperf for the readings.
    # It runs a root-owned copy of the script, not the one in your home.
    echo "Setting up the disk health check (needs sudo)"
    if ! command -v smartctl >/dev/null; then
        echo "Installing smartmontools (smartctl) for drive SMART data"
        sudo apt-get install -y smartmontools >/dev/null || echo "Could not install smartmontools; run: sudo apt-get install smartmontools" >&2
    fi
    sudo install -d -m 755 "$HLIB" /var/lib/serverperf
    sudo install -m 755 "$DIR/serverstat.py" "$HLIB/serverstat.py"
    PY="$(command -v python3)"
    sudo tee "$HUNIT" >/dev/null <<UNITEOF
[Unit]
Description=ServerPerf disk and RAID health check

[Service]
Type=oneshot
ExecStart=$PY $HLIB/serverstat.py --health-write
Nice=10
UNITEOF
    sudo tee "$HTIMER" >/dev/null <<UNITEOF
[Unit]
Description=ServerPerf disk and RAID health check every 5 minutes

[Timer]
OnBootSec=1min
OnUnitActiveSec=5min

[Install]
WantedBy=timers.target
UNITEOF
    sudo systemctl daemon-reload
    sudo systemctl enable --now serverperf-health.timer >/dev/null 2>&1
    sudo systemctl start serverperf-health.service || true
    if [ -f /var/lib/serverperf/disk-health.json ]; then
        asme python3 "$DIR/serverstat.py" --text | grep -E '^(RAID|VD |PD |HLTH)' || true
    fi
    RAIDTOOL=""
    for t in perccli64 perccli storcli64 storcli /opt/MegaRAID/perccli/perccli64 /opt/MegaRAID/storcli/storcli64; do
        if command -v "$t" >/dev/null 2>&1 || [ -x "$t" ]; then RAIDTOOL="$t"; break; fi
    done
    if [ -z "$RAIDTOOL" ] && ls /sys/bus/pci/drivers/megaraid_sas/0000:* >/dev/null 2>&1; then
        echo
        echo "A Dell PERC / MegaRAID controller is present, but Dell's perccli tool isn't installed."
        echo "Drive SMART data works without it; for RAID volume, drive state and battery status,"
        echo "install Dell PERCCLI from the desktop app (server name menu > Server tools), or"
        echo "download PERCCLI for Linux from Dell (search \"PERCCLI\" at dell.com/support), then:"
        echo "  tar xzf PERCCLI_*.tar.gz && sudo dpkg -i \$(find . -name 'perccli_*.deb' | head -1)"
        echo "If the download only has an .rpm: sudo apt-get install -y rpm2cpio cpio && rpm2cpio perccli-*.rpm | (cd / && sudo cpio -idm)"
        echo "It installs to /opt/MegaRAID/perccli and is picked up on the next check."
    fi
fi
if [ "$IPMI" = 1 ]; then
    # Fans, power draw and board sensors from the server's BMC (Dell iDRAC),
    # read through the local IPMI interface by a small root service.
    sudo modprobe ipmi_devintf 2>/dev/null || true
    sudo modprobe ipmi_si 2>/dev/null || true
    if [ -e /dev/ipmi0 ] || [ -e /dev/ipmi/0 ] || [ -e /dev/ipmidev/0 ]; then
        echo "Setting up fan and power readings from the BMC (needs sudo)"
        printf 'ipmi_devintf\nipmi_si\n' | sudo tee /etc/modules-load.d/serverperf-ipmi.conf >/dev/null
        if ! command -v ipmitool >/dev/null; then
            echo "Installing ipmitool"
            sudo apt-get install -y ipmitool >/dev/null || echo "Could not install ipmitool; run: sudo apt-get install ipmitool" >&2
        fi
        sudo install -d -m 755 "$HLIB" /var/lib/serverperf
        sudo install -m 755 "$DIR/serverstat.py" "$HLIB/serverstat.py"
        PY="$(command -v python3)"
        sudo tee "$IUNIT" >/dev/null <<UNITEOF
[Unit]
Description=ServerPerf fan, power and board sensor readings (IPMI)
After=local-fs.target

[Service]
ExecStart=$PY $HLIB/serverstat.py --ipmi-loop
Restart=always
RestartSec=30
Nice=10

[Install]
WantedBy=multi-user.target
UNITEOF
        sudo systemctl daemon-reload
        sudo systemctl enable serverperf-ipmi.service >/dev/null 2>&1
        sudo systemctl restart serverperf-ipmi.service
        sleep 4
        asme python3 "$DIR/serverstat.py" --text | grep -E '^IPMI' || echo "No IPMI readings yet. Check: journalctl -u serverperf-ipmi -n 30"
    else
        echo "No IPMI interface found (no /dev/ipmi0), so fans and power aren't shown."
    fi
fi
if [ "$CONTROLS" = 1 ]; then
    # Server controls in the desktop app (restart a service, install updates,
    # reboot...) go through one small root-owned helper. The sudo rule below
    # lets your user run exactly that file without a password, and nothing
    # else; the helper checks every argument itself.
    echo "Setting up server controls for the desktop app (needs sudo)"
    fetch "$ADMIN_URL" "$DIR/serverperf-admin.new"
    asme mv "$DIR/serverperf-admin.new" "$DIR/serverperf-admin"
    sudo install -d -m 755 "$HLIB"
    sudo install -o root -g root -m 755 "$DIR/serverperf-admin" "$HLIB/serverperf-admin"
    TMP="$(mktemp)"
    printf '# ServerPerf: lets %s run only the ServerPerf admin helper as root.\n%s ALL=(root) NOPASSWD: %s/serverperf-admin\n' "$ME" "$ME" "$HLIB" > "$TMP"
    if sudo visudo -cf "$TMP" >/dev/null; then
        sudo install -o root -g root -m 440 "$TMP" "$SUDOERS"
        echo "Controls OK: $ME may run $HLIB/serverperf-admin with sudo (nothing else)."
    else
        echo "Could not validate the sudo rule, so server controls stay off." >&2
    fi
    rm -f "$TMP"
else
    sudo rm -f "$SUDOERS" "$HLIB/serverperf-admin" 2>/dev/null || true
fi
if [ "$WEB" = 1 ]; then
    # The web dashboard: the same readings in any browser on your home
    # network (Linux, Mac, phone). Read-only, password protected, and it
    # only listens on this server's home-network address.
    echo "Setting up the web dashboard (needs sudo)"
    asme mkdir -p "$DIR/web"
    fetch "$RAW/serverperf-web.py" "$DIR/serverperf-web.py.new" && asme mv "$DIR/serverperf-web.py.new" "$DIR/serverperf-web.py"
    fetch "$RAW/web/index.html" "$DIR/web/index.html.new" && asme mv "$DIR/web/index.html.new" "$DIR/web/index.html"
    # Phone home-screen app: manifest, service worker and icons.
    asme mkdir -p "$DIR/web/icons"
    for f in manifest.webmanifest sw.js icons/icon-192.png icons/icon-512.png icons/icon-maskable-512.png icons/apple-touch-icon.png; do
        fetch "$RAW/web/$f" "$DIR/web/$f.new" && asme mv "$DIR/web/$f.new" "$DIR/web/$f" || echo "  (couldn't download web/$f; the home-screen icon may be missing)" >&2
    done
    if [ -n "$WEB_PORT" ]; then asme python3 "$DIR/serverperf-web.py" --save --port "$WEB_PORT" >/dev/null; fi
    WEB_PW=""
    if [ "$WEB_NEWPW" = 1 ] || ! asme python3 "$DIR/serverperf-web.py" --has-password; then
        if [ "$NONINTERACTIVE" = 0 ] && [ -r /dev/tty ] && [ -w /dev/tty ]; then
            while true; do
                printf 'Choose a password for the web dashboard (6+ characters): ' > /dev/tty
                read -rs P1 < /dev/tty; echo > /dev/tty
                printf 'Same again: ' > /dev/tty
                read -rs P2 < /dev/tty; echo > /dev/tty
                if [ "$P1" != "$P2" ]; then echo "They didn't match, try again." > /dev/tty
                elif [ "${#P1}" -lt 6 ]; then echo "Too short, try again." > /dev/tty
                else break; fi
            done
            printf '%s\n' "$P1" | asme python3 "$DIR/serverperf-web.py" --set-password
            unset P1 P2
        else
            WEB_PW="$(python3 -c 'import secrets; print(secrets.token_urlsafe(9))')"
            printf '%s\n' "$WEB_PW" | asme python3 "$DIR/serverperf-web.py" --set-password
        fi
    fi
    PY="$(command -v python3)"
    sudo tee "$WUNIT" >/dev/null <<UNITEOF
[Unit]
Description=ServerPerf web dashboard
After=network-online.target
Wants=network-online.target

[Service]
User=$ME
ExecStart=$PY $DIR/serverperf-web.py --serve
Restart=always
RestartSec=5
Nice=5

[Install]
WantedBy=multi-user.target
UNITEOF
    sudo systemctl daemon-reload
    sudo systemctl enable serverperf-web.service >/dev/null 2>&1
    sudo systemctl restart serverperf-web.service
    WPORT="$(python3 -c 'import json,os; print(json.load(open(os.path.expanduser("~/serverperf/web.json"))).get("port", 8765))' 2>/dev/null || echo 8765)"
    if command -v ufw >/dev/null && sudo ufw status 2>/dev/null | grep -q "Status: active"; then
        for net in 10.0.0.0/8 172.16.0.0/12 192.168.0.0/16; do
            sudo ufw allow from "$net" to any port "$WPORT" proto tcp comment "ServerPerf web dashboard (LAN)" >/dev/null || true
        done
        echo "Firewall (ufw): opened port $WPORT to home-network addresses only."
    fi
    sleep 2
    if systemctl is-active --quiet serverperf-web.service; then
        echo
        echo "Web dashboard running. Open this in any browser on your home network:"
        echo "    $(asme python3 "$DIR/serverperf-web.py" --url)"
        if [ -n "$WEB_PW" ]; then
            echo "Password (made up for you, since there was no keyboard to ask): $WEB_PW"
            echo "Change it with: python3 $DIR/serverperf-web.py --set-password"
        fi
        echo
    else
        echo "Web dashboard did not start. Check: journalctl -u serverperf-web -n 30" >&2
    fi
else
    if [ -f "$WUNIT" ]; then
        sudo systemctl disable --now serverperf-web.service 2>/dev/null || true
        sudo rm -f "$WUNIT"
        sudo systemctl daemon-reload
        echo "Web dashboard turned off."
    fi
fi
if [ "$DBOT" = 1 ]; then
    # Discord commands (/status, /restart win11...) through your own Discord
    # bot. The service waits quietly until a bot token is saved with --setup.
    echo "Setting up the Discord command bot (needs sudo)"
    fetch "$RAW/serverperf-discord.py" "$DIR/serverperf-discord.py.new" && asme mv "$DIR/serverperf-discord.py.new" "$DIR/serverperf-discord.py"
    PY="$(command -v python3)"
    sudo tee "$DUNIT" >/dev/null <<UNITEOF
[Unit]
Description=ServerPerf Discord command bot
After=network-online.target
Wants=network-online.target

[Service]
User=$ME
ExecStart=$PY $DIR/serverperf-discord.py --run
Restart=always
RestartSec=15
Nice=5

[Install]
WantedBy=multi-user.target
UNITEOF
    sudo systemctl daemon-reload
    sudo systemctl enable serverperf-discord.service >/dev/null 2>&1
    sudo systemctl restart serverperf-discord.service
    if [ "$DBOT_SETUP" = 1 ] && [ "$NONINTERACTIVE" = 0 ] && [ -r /dev/tty ]; then
        python3 "$DIR/serverperf-discord.py" --setup < /dev/tty
    elif python3 -c 'import json,os,sys; sys.exit(0 if json.load(open(os.path.expanduser("~/serverperf/discord-bot.json"))).get("token") else 1)' 2>/dev/null; then
        echo "Discord bot running (settings: python3 $DIR/serverperf-discord.py --show)"
    else
        echo "Discord bot installed but has no token yet. To use Discord commands, make a bot"
        echo "(see the README, \"Discord commands\") and run: python3 $DIR/serverperf-discord.py --setup"
    fi
else
    if [ -f "$DUNIT" ]; then
        sudo systemctl disable --now serverperf-discord.service 2>/dev/null || true
        sudo rm -f "$DUNIT"
        sudo systemctl daemon-reload
        echo "Discord bot turned off."
    fi
fi
# What's installed, for the desktop app's update check, and the options used,
# so an update from the app keeps them.
asme python3 - "$DIR/version.json" "$COMMIT" "$BRANCH" ${OPTS[@]+"${OPTS[@]}"} <<'PYEOF'
import json, sys, time
path, commit, branch, opts = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4:]
with open(path + ".new", "w") as f:
    json.dump({"commit": commit or None, "branch": branch, "installed": int(time.time()), "options": opts}, f)
    f.write("\n")
import os
os.replace(path + ".new", path)
PYEOF
echo "Done.${COMMIT:+ Installed commit ${COMMIT:0:7}.}"
