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
# Options (after "bash -s --"):  --branch NAME   --no-recorder   --no-health   --no-ipmi   --no-controls   --uninstall
set -euo pipefail

BRANCH=main
RECORDER=1
HEALTH=1
IPMI=1
CONTROLS=1
UNINSTALL=0
while [ $# -gt 0 ]; do
    case "$1" in
        --branch) BRANCH="$2"; shift 2 ;;
        --no-recorder) RECORDER=0; shift ;;
        --no-health) HEALTH=0; shift ;;
        --no-ipmi) IPMI=0; shift ;;
        --no-controls) CONTROLS=0; shift ;;
        --uninstall) UNINSTALL=1; shift ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
done

DIR="$HOME/serverperf"
UNIT=/etc/systemd/system/serverperf-recorder.service
HUNIT=/etc/systemd/system/serverperf-health.service
HTIMER=/etc/systemd/system/serverperf-health.timer
HLIB=/usr/local/lib/serverperf
IUNIT=/etc/systemd/system/serverperf-ipmi.service
URL="https://raw.githubusercontent.com/Fultzy/SSHStats_Local/$BRANCH/server/serverstat.py"
ADMIN_URL="https://raw.githubusercontent.com/Fultzy/SSHStats_Local/$BRANCH/server/serverperf-admin"
SUDOERS=/etc/sudoers.d/serverperf

fetch() {
    if command -v curl >/dev/null; then curl -fsSL "$1" -o "$2"; else wget -qO "$2" "$1"; fi
}

if [ "$UNINSTALL" = 1 ]; then
    sudo systemctl disable --now serverperf-recorder.service serverperf-health.timer serverperf-ipmi.service 2>/dev/null || true
    sudo rm -f "$UNIT" "$HUNIT" "$HTIMER" "$IUNIT" /etc/modules-load.d/serverperf-ipmi.conf "$SUDOERS"
    sudo rm -rf "$HLIB" /var/lib/serverperf
    sudo systemctl daemon-reload
    echo "Services, admin helper and sudo rule removed. Recorder removed. History is still in $DIR/history.db (delete it if you like)."
    exit 0
fi

mkdir -p "$DIR"
echo "Downloading serverstat.py ($BRANCH)"
if command -v curl >/dev/null; then
    curl -fsSL "$URL" -o "$DIR/serverstat.py.new"
else
    wget -qO "$DIR/serverstat.py.new" "$URL"
fi
mv "$DIR/serverstat.py.new" "$DIR/serverstat.py"
python3 "$DIR/serverstat.py" --text >/dev/null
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
User=$USER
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
        python3 "$DIR/serverstat.py" --text | grep -E '^(RAID|VD |PD |HLTH)' || true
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
        python3 "$DIR/serverstat.py" --text | grep -E '^IPMI' || echo "No IPMI readings yet. Check: journalctl -u serverperf-ipmi -n 30"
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
    mv "$DIR/serverperf-admin.new" "$DIR/serverperf-admin"
    sudo install -d -m 755 "$HLIB"
    sudo install -o root -g root -m 755 "$DIR/serverperf-admin" "$HLIB/serverperf-admin"
    ME="$(id -un)"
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
echo "Done."
