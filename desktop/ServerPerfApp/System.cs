using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>The "Services and updates" card: failed systemd units, pending apt updates, restart needed.</summary>
    partial class MainWindow
    {
        Border SystemCard(Dictionary<string, object> sy)
        {
            var failed = Json.Arr(sy, "failed_units");
            double? upd = Json.Num(sy, "updates"), sec = Json.Num(sy, "security_updates");
            bool reboot = Json.Get(sy, "reboot_required") is bool && (bool)Json.Get(sy, "reboot_required");
            double worst = failed.Length > 0 ? 2 : (sec ?? 0) > 0 || reboot ? 1 : 0;
            string word = failed.Length > 0 ? failed.Length + " failed" : (sec ?? 0) > 0 ? "Updates" : reboot ? "Restart" : "All good";
            double? checkedAt = Json.Num(sy, "apt_checked");
            bool win = Json.Str(sy, "manager") == "windows";
            string note = checkedAt == null ? (win ? "Windows services and Windows Update" : "systemd and apt") :
                (win ? "Windows Update checked " : "package lists checked ") + Fmt.Span(Math.Max(0, (Json.Num(lastSample, "time") ?? 0) - checkedAt.Value)) + " ago";
            StackPanel body;
            var card = TitledCard("Services and updates", word, SevColor(worst), out body, note);

            if (failed.Length == 0)
                body.Children.Add(HealthRow(0, "Services", "none failed", ""));
            foreach (var u in failed)
            {
                var row = HealthRow(2, Json.Str(u, "unit"), Json.Str(u, "sub"), Json.Str(u, "description"));
                row.ToolTip = win ? "An automatic service that stopped with an error. See why in Event Viewer, or: Get-Service " + Json.Str(u, "unit")
                    : "See why on the server:  systemctl status " + Json.Str(u, "unit");
                body.Children.Add(row);
                if (!win) body.Children.Add(FailedServiceButtons(Json.Str(u, "unit")));
            }
            if (upd != null)
            {
                var row = HealthRow((sec ?? 0) > 0 ? 1 : 0, "Updates",
                    upd == 0 ? "up to date" : Fmt.Num(upd, "0") + " waiting",
                    (sec ?? 0) > 0 ? Fmt.Num(sec, "0") + " security" : "");
                row.ToolTip = win ? "Install them with Windows Update on the server" : "Install them with the Install updates button below";
                row.Margin = new Thickness(0, 8, 0, 3);
                body.Children.Add(row);
            }
            if (reboot)
            {
                var pk = Json.Arr(sy, "reboot_pkgs").OfType<string>().ToArray();
                var row = HealthRow(1, "Restart needed", "yes", pk.Length > 0 ? "for " + string.Join(", ", pk.Take(3)) + (pk.Length > 3 ? " ..." : "") : "");
                row.ToolTip = win ? "Windows needs a restart to finish installing updates" : "Updates are installed but only take effect after a restart (Restart server button below)";
                body.Children.Add(row);
            }
            foreach (var e in Json.Arr(sy, "errors").OfType<string>())
            {
                var t = Text(e, 12, Theme.Dim);
                t.TextWrapping = TextWrapping.Wrap;
                t.Margin = new Thickness(0, 8, 0, 0);
                body.Children.Add(t);
            }
            var btns = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            var all = SmallButton("All services", "Every service on the server, with start, stop, restart and logs");
            all.Click += (s, e) => ShowServices();
            btns.Children.Add(all);
            var updb = SmallButton((upd ?? 0) > 0 ? "Install updates" : reboot ? "Restart server" : "Updates",
                "See what's waiting, install it with live progress, and restart if needed");
            updb.Click += (s, e) => ShowUpdates();
            btns.Children.Add(updb);
            if (!win) body.Children.Add(btns);   // those windows drive systemd and apt
            return card;
        }
    }
}
