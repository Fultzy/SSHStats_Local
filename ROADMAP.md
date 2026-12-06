# Roadmap

Done so far: live console view, history recorder, alerts with Windows pop-ups,
desktop app (Overview, History, Instances tabs), VMs and containers, PERC RAID
and SMART disk health, and remembered window size and position.

Next, in this order. Each item is one pull request and gets ticked here when it lands.

- [x] **1. Settings page in the app.** Change alert limits, the refresh rate,
      and which disks and sensors are hidden from the app, instead of editing
      `alerts.json` on the server.
- [x] **2. Start with Windows, to the tray.** The app starts at login, quietly in
      the tray, and keeps watching for alerts.
- [x] **3. Multiple servers.** Add more than one server and switch between them
      from the title bar. Alerts come from all of them.
- [x] **4. Services and updates.** Failed systemd services, and pending Ubuntu
      and security updates (plus "restart required"), with alerts.
- [x] **5. Fans and power (IPMI).** The T330's fan speeds, power draw and
      iDRAC sensors through `ipmitool`, charted and alerted on.

## Server controls

Approved after the first roadmap. Anything that stops or changes something asks
first. Actions that need root go through one small root-owned helper that
allows only these actions (a narrow sudoers rule), never blanket sudo.

- [x] **1. Instances.** Start, stop (force stop if it hangs), restart and snapshot
      VMs and containers, and open a shell inside one.
- [x] **2. Services.** Start or restart a systemd service and read its recent logs.
- [x] **3. Updates.** Install pending updates with live progress, then restart if needed.
- [x] **4. Power.** Restart or shut down the server, and power it on again through
      the iDRAC.
- [x] **5. Housekeeping.** Clear the apt cache and old packages, prune old
      snapshots, and find the biggest folders on a disk.
- [x] **6. Terminal.** One click for an SSH terminal to the server or an instance.
- [x] **7. Server tools.** Detect missing dependencies (Incus, LXD, Docker, Podman,
      smartmontools, PERCCLI, NVIDIA driver, ipmitool), offer the choices that fit,
      and install the picked ones.
- [x] **8. Backups tab.** Find backup jobs (timers, cron, snapshot schedules) for any
      tool; last run, result, next run; Run now and logs for timer jobs.
