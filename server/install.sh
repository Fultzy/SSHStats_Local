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
# Options (after "bash -s --"):  --branch NAME   --no-recorder   --uninstall
set -euo pipefail

BRANCH=main
RECORDER=1
UNINSTALL=0
while [ $# -gt 0 ]; do
    case "$1" in
        --branch) BRANCH="$2"; shift 2 ;;
        --no-recorder) RECORDER=0; shift ;;
        --uninstall) UNINSTALL=1; shift ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
done

DIR="$HOME/serverperf"
UNIT=/etc/systemd/system/serverperf-recorder.service
URL="https://raw.githubusercontent.com/Fultzy/SSHStats_Local/$BRANCH/server/serverstat.py"

if [ "$UNINSTALL" = 1 ]; then
    sudo systemctl disable --now serverperf-recorder.service 2>/dev/null || true
    sudo rm -f "$UNIT"
    sudo systemctl daemon-reload
    echo "Recorder removed. History is still in $DIR/history.db (delete it if you like)."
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
Description=ServerPerf history recorder
After=local-fs.target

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
echo "Done."
