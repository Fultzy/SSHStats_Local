using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>The Backups tab: every backup job the server script finds (systemd timers, cron lines,
    /// Incus / LXD snapshot schedules), whatever tool runs it, with last run, result and next run.
    /// Timer jobs can be started now (root helper: backup-run UNIT) and their logs opened.</summary>
    partial class MainWindow
    {
        ScrollViewer backupsPage;
        readonly FlowPanel backupTop = new FlowPanel { MinColumn = 420, MaxColumns = 2 };
        readonly FlowPanel backupCards = new FlowPanel { MinColumn = 420, MaxColumns = 3 };
        DateTime backupsAt = DateTime.MinValue;
        bool backupsLoading;

        UIElement BuildBackupsPage()
        {
            var stack = new StackPanel { Margin = new Thickness(14, 0, 14, 14) };
            stack.Children.Add(backupTop);
            stack.Children.Add(backupCards);
            backupsPage = Scroll(stack);
            backupsPage.Visibility = Visibility.Collapsed;
            return backupsPage;
        }

        async void LoadBackups()
        {
            if (backupsLoading || string.IsNullOrEmpty(server)) return;
            backupsLoading = true;
            string srv = server;
            backupsAt = DateTime.Now;
            if (backupTop.Children.Count == 0) backupTop.Children.Add(Pill(Theme.Accent, "Looking for backup jobs on " + srv + " ...", null));
            Dictionary<string, object> d = null;
            string error = null;
            try { d = Json.Parse(await Ssh.RunJson(srv, Config.Python + " " + Config.RemoteScript + " --backups")); }
            catch (Exception e)
            {
                error = e.Message.Contains("unrecognized arguments")
                    ? "The server script is too old for this. Update it in PowerShell with:\n\n" + string.Format(ServerUpdateCmd, srv)
                    : e.Message;
            }
            backupsLoading = false;
            if (srv != server) return;
            RenderBackups(d, error);
        }

        static string When(object unix)
        {
            double? t = Json.ToNum(unix);
            if (t == null) return "never";
            var local = Fmt.Local(t.Value);
            double ago = (DateTime.Now - local).TotalSeconds;
            string rel = ago >= 0 ? Fmt.Span(ago) + " ago" : "in " + Fmt.Span(-ago);
            return rel + "  (" + local.ToString(local.Date == DateTime.Today ? "HH:mm" : "ddd d MMM HH:mm") + ")";
        }

        static Tuple<string, Color> BackupState(object j)
        {
            string r = Json.Str(j, "result");
            double? last = Json.Num(j, "last_start");
            switch (r)
            {
                case "success": return Tuple.Create(Json.Str(j, "kind") == "snapshots" ? "Last snapshot" : "Succeeded", Theme.Green);
                case "failed": return Tuple.Create("Failed", Theme.Red);
                case "running": return Tuple.Create("Running", Theme.Accent);
                case "unknown": return Tuple.Create(last != null ? "Ran" : "Unknown", Theme.Yellow);
                default: return Tuple.Create(last != null ? "Ran" : "Not run yet", Color.FromRgb(0x8b, 0x93, 0x9e));
            }
        }

        void RenderBackups(Dictionary<string, object> d, string error)
        {
            backupTop.Children.Clear();
            backupCards.Children.Clear();
            StackPanel body;

            var refresh = SmallButton("Refresh", "Look for backup jobs again");
            refresh.Click += (s, e) => LoadBackups();

            if (error != null || d == null)
            {
                var c = TitledCard("Backups", null, Theme.Red, out body);
                var t = Text(error ?? "No answer from the server.", 13.5, Theme.B(Theme.Red));
                t.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(t);
                refresh.HorizontalAlignment = HorizontalAlignment.Left;
                refresh.Margin = new Thickness(0, 12, 0, 0);
                body.Children.Add(refresh);
                FlowPanel.SetWide(c, true);
                backupTop.Children.Add(c);
                return;
            }

            var jobs = Json.Arr(d, "jobs");
            int failed = jobs.Count(q => Json.Str(q, "result") == "failed");
            int running = jobs.Count(q => Json.Str(q, "result") == "running");
            double? newest = jobs.Select(q => Json.Num(q, "last_start")).Where(x => x != null).DefaultIfEmpty(null).Max();
            string head = jobs.Length == 0 ? "none found" : failed > 0 ? failed + " failed" : running > 0 ? running + " running" : "all OK";
            var sum = TitledCard("Backups", head, jobs.Length == 0 ? Theme.Yellow : failed > 0 ? Theme.Red : Theme.Green, out body,
                jobs.Length + " job" + (jobs.Length == 1 ? "" : "s") + " found  ·  checked " + DateTime.Now.ToString("HH:mm"));
            body.Children.Add(Stats(
                S("Jobs", jobs.Length.ToString()),
                S("Failed", failed.ToString(), failed > 0 ? Theme.B(Theme.Red) : null),
                S("Running", running.ToString(), running > 0 ? Theme.B(Theme.Accent) : null),
                S("Latest run", newest == null ? "never" : Fmt.Span(Math.Max(0, (DateTime.Now - Fmt.Local(newest.Value)).TotalSeconds)) + " ago")));
            var tools = Json.Arr(d, "tools").Select(x => x as string).Where(x => x != null).ToList();
            var tl = Text("Backup tools installed: " + (tools.Count == 0 ? "none found" : string.Join(", ", tools)), 12.5, Theme.Dim);
            tl.Margin = new Thickness(0, 12, 0, 0);
            tl.TextWrapping = TextWrapping.Wrap;
            body.Children.Add(tl);
            if (jobs.Length == 0)
            {
                var hint = Text("ServerPerf looks for systemd timers, cron lines and Incus/LXD snapshot schedules whose name or command mentions a backup tool "
                    + "(restic, borg, borgmatic, kopia, rsnapshot, rsync, rclone, duplicati, duplicity, timeshift, sanoid/syncoid, incus export, and more). "
                    + "Nothing matched on this server.", 13, Theme.Title);
                hint.TextWrapping = TextWrapping.Wrap;
                hint.Margin = new Thickness(0, 10, 0, 0);
                body.Children.Add(hint);
            }
            if (Json.Get(d, "root_crontab_hidden") is bool && (bool)Json.Get(d, "root_crontab_hidden"))
            {
                var n = Text("Jobs in root's personal crontab (sudo crontab -e) can't be seen from here; /etc/crontab, /etc/cron.d and timers are.", 12, Theme.Dim);
                n.TextWrapping = TextWrapping.Wrap;
                n.Margin = new Thickness(0, 6, 0, 0);
                body.Children.Add(n);
            }
            foreach (var err in Json.Arr(d, "errors"))
            {
                var n = Text(err as string ?? "", 12, Theme.B(Theme.Yellow));
                n.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(n);
            }
            refresh.HorizontalAlignment = HorizontalAlignment.Left;
            refresh.Margin = new Thickness(0, 12, 0, 0);
            body.Children.Add(refresh);
            FlowPanel.SetWide(sum, true);
            backupTop.Children.Add(sum);

            var ordered = jobs.OrderBy(q => Json.Str(q, "result") == "failed" ? 0 : Json.Str(q, "result") == "running" ? 1 : 2)
                              .ThenBy(q => Json.Str(q, "kind") == "snapshots" ? 1 : 0).ThenBy(q => Json.Str(q, "name")).ToList();
            foreach (var job in ordered) backupCards.Children.Add(BackupCard(job));
        }

        Border BackupCard(object j)
        {
            string kind = Json.Str(j, "kind"), unit = Json.Str(j, "unit"), name = Json.Str(j, "name") ?? "?";
            var state = BackupState(j);
            var body = new StackPanel();

            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            var st = Text(state.Item1, 15, Theme.B(state.Item2), FontWeights.SemiBold);
            DockPanel.SetDock(st, Dock.Right);
            head.Children.Add(st);
            var titles = new StackPanel();
            var nt = Text(name, 16, Theme.Text, FontWeights.SemiBold);
            nt.TextTrimming = TextTrimming.CharacterEllipsis;
            nt.ToolTip = name;
            titles.Children.Add(nt);
            var sub = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            sub.Children.Add(Badge(Json.Str(j, "tool") ?? "script", Theme.Teal));
            string where = kind == "timer" ? "systemd timer" : kind == "cron" ? "cron" : "automatic snapshots";
            sub.Children.Add(Text(where + (string.IsNullOrEmpty(Json.Str(j, "user")) ? "" : "  ·  as " + Json.Str(j, "user")), 12, Theme.Dim));
            titles.Children.Add(sub);
            head.Children.Add(titles);
            body.Children.Add(head);

            Action<string, string> line = (label, value) =>
            {
                if (string.IsNullOrEmpty(value)) return;
                var row = new DockPanel { Margin = new Thickness(0, 3, 0, 0) };
                var l = Text(label.ToUpperInvariant(), 11, Theme.Dim, FontWeights.SemiBold);
                l.Width = 92;
                l.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(l, Dock.Left);
                row.Children.Add(l);
                var v = Text(value, 13, Theme.Title);
                v.TextTrimming = TextTrimming.CharacterEllipsis;
                v.ToolTip = value;
                row.Children.Add(v);
                body.Children.Add(row);
            };
            line("Schedule", Json.Str(j, "schedule"));
            line(kind == "snapshots" ? "Newest" : "Last run", When(Json.Get(j, "last_start")));
            double? s0 = Json.Num(j, "last_start"), s1 = Json.Num(j, "last_end");
            if (s0 != null && s1 != null && s1 >= s0) line("Took", Fmt.Span(s1.Value - s0.Value));
            if (Json.Num(j, "next_run") != null) line("Next run", When(Json.Get(j, "next_run")));
            if (Json.Str(j, "result") == "failed" && Json.Str(j, "exit_code") != null) line("Exit code", Json.Str(j, "exit_code"));
            if (kind == "snapshots") line("Snapshots", Fmt.Num(Json.Num(j, "count"), "0"));
            if (kind == "cron") line("From", Json.Str(j, "source"));
            string cmd = Json.Str(j, "command");
            if (!string.IsNullOrEmpty(cmd))
            {
                var c = new TextBlock
                {
                    Text = cmd, FontFamily = new FontFamily("Consolas"), FontSize = 12, Foreground = Theme.Dim, ToolTip = cmd,
                    TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 8, 0, 0),
                };
                body.Children.Add(c);
            }

            var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            if (kind == "timer" && !string.IsNullOrEmpty(unit))
            {
                var run = SmallButton("Run now", "Start " + unit + " now, outside its schedule");
                run.IsEnabled = Json.Str(j, "result") != "running";
                run.Click += (s, e) => RunBackupNow(unit, name);
                buttons.Children.Add(run);
                var logs = SmallButton("Logs", "Recent journal lines for " + unit);
                logs.Click += (s, e) => ShowLogs(unit);
                buttons.Children.Add(logs);
            }
            if (kind == "snapshots")
            {
                string inst = Json.Str(j, "instance"), src = Json.Str(j, "source") ?? "incus";
                var sn = SmallButton("Snapshots", "Take, restore or delete snapshots of " + inst);
                sn.Click += (s, e) => ShowSnapshots(inst, src);
                buttons.Children.Add(sn);
            }
            if (kind == "cron")
            {
                var t = Text("Cron jobs run on their schedule; open a terminal (>_) to run one by hand.", 12, Theme.Dim);
                t.TextWrapping = TextWrapping.Wrap;
                buttons.Children.Add(t);
            }
            body.Children.Add(buttons);
            return Card(body, new Thickness(16, 12, 16, 14));
        }

        async void RunBackupNow(string unit, string name)
        {
            string srv = server;
            if (!Confirm("Run " + name + " now on " + srv + "?\n\nIt runs as it would on schedule, so it may take a while and load the disks and network.",
                "Run backup", null, "Run now"))
                return;
            var r = await Admin(srv, "backup-run " + unit);
            if (!IsOk(r))
            {
                string m = Json.Str(r, "message") ?? "no answer";
                if (m.Contains("unknown action")) m = "The server helper is too old for this. Update it in PowerShell with:\n\n" + string.Format(ServerUpdateCmd, srv);
                Tell(m, "Run backup");
                return;
            }
            await Task.Delay(3000);
            if (srv == server) LoadBackups();
        }
    }
}
