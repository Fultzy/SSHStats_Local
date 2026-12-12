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
        readonly FlowPanel backupCards = new FlowPanel { MinColumn = 420, MaxColumns = 1 };
        DateTime backupsAt = DateTime.MinValue;
        bool backupsLoading;
        Dictionary<string, object> lastBackups;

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
            return rel + "  (" + local.ToString(Fmt.Tf(local.Date == DateTime.Today ? "HH:mm" : "ddd d MMM HH:mm")) + ")";
        }

        static Tuple<string, Color> BackupState(object j)
        {
            string r = Json.Str(j, "result");
            double? last = Json.Num(j, "last_start");
            if (r != "running" && Json.Str(j, "kind") == "timer" && Flag(j, "paused")) return Tuple.Create("Paused", Color.FromRgb(0x8b, 0x93, 0x9e));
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
            liveBackups.Clear();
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

            lastBackups = d;
            var all = Json.Arr(d, "jobs");
            var jobs = all.Where(q => Json.Str(q, "kind") != "snapshots").ToList();
            var snaps = all.Where(q => Json.Str(q, "kind") == "snapshots").ToList();
            int failed = jobs.Count(q => Json.Str(q, "result") == "failed");
            int running = jobs.Count(q => Json.Str(q, "result") == "running");
            int missed = snaps.Count(q => Flag(q, "missed"));
            double? newest = jobs.Select(q => Json.Num(q, "last_start")).Where(x => x != null).DefaultIfEmpty(null).Max();
            double? next = all.Select(q => Json.Num(q, "next_run")).Where(x => x != null && x > DateTimeOffset.UtcNow.ToUnixTimeSeconds()).DefaultIfEmpty(null).Min();
            var targets = jobs.SelectMany(q => Json.Arr(q, "targets")).GroupBy(x => Json.Str(x, "path")).Select(g => g.First()).ToList();
            double stored = targets.Sum(x => Json.Num(x, "size") ?? 0);
            var tightest = targets.Where(x => Json.Num(x, "disk_total") > 0)
                                  .OrderBy(x => (Json.Num(x, "disk_free") ?? 0) / (Json.Num(x, "disk_total") ?? 1)).FirstOrDefault();

            string head = all.Length == 0 ? "none found" : failed > 0 ? failed + " failed" : running > 0 ? running + " running"
                : missed > 0 ? missed + " missed" : "all OK";
            Color headColor = all.Length == 0 ? Theme.Yellow : failed > 0 ? Theme.Red : running > 0 ? Theme.Accent : missed > 0 ? Theme.Yellow : Theme.Green;
            var sum = TitledCard("Backups", head, headColor, out body,
                jobs.Count + " backup job" + (jobs.Count == 1 ? "" : "s") + "  ·  " + snaps.Count + " snapshot schedule" + (snaps.Count == 1 ? "" : "s")
                + "  ·  checked " + DateTime.Now.ToString(Fmt.Tf("HH:mm")));
            body.Children.Add(BigStats(
                S("Last backup", newest == null ? "never" : Ago(newest.Value)),
                S("Next", next == null ? "-" : In(next.Value)),
                S("Failed (30 days)", jobs.Sum(q => Json.Arr(q, "runs").Count(r => Json.Get(r, "ok") is bool && !(bool)Json.Get(r, "ok"))).ToString(),
                    failed > 0 ? Theme.B(Theme.Red) : null),
                S("Backup data", targets.Count == 0 ? "-" : Fmt.Bytes(stored) + (targets.Any(x => Flag(x, "size_partial")) ? "+" : "")),
                S("Free there", tightest == null ? "-" : Fmt.Bytes(Json.Num(tightest, "disk_free")),
                    tightest != null && (Json.Num(tightest, "disk_free") ?? 0) / (Json.Num(tightest, "disk_total") ?? 1) < 0.1 ? Theme.B(Theme.Red) : null)));
            var tools = Json.Arr(d, "tools").Select(x => x as string).Where(x => x != null).ToList();
            var foot = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(refresh, Dock.Right);
            foot.Children.Add(refresh);
            var keys = jobs.Select(BackupCardKey).Concat(PcBackup.Load().Where(x => x.Server == server).Select(x => PcCardKey(x))).ToList();
            if (keys.Count > 0)
            {
                bool anyOpen = keys.Any(k => !settings.CollapsedBackups.Contains(k));
                var fold = SmallButton(anyOpen ? "Collapse all" : "Expand all", anyOpen ? "Show each backup as one line" : "Show every backup's details");
                fold.Click += (s, e) =>
                {
                    settings.CollapsedBackups.RemoveAll(k => keys.Contains(k));
                    if (anyOpen) settings.CollapsedBackups.AddRange(keys);
                    settings.Save();
                    RenderBackups(lastBackups, null);
                };
                DockPanel.SetDock(fold, Dock.Right);
                foot.Children.Add(fold);
            }
            var newJob = SmallButton("New backup job...", "Back up folders on the server or on this PC, on a schedule");
            newJob.Tag = "on";
            var known = targets.Select(x => Json.Str(x, "path")).Where(x => x != null).ToList();
            newJob.Click += (s, e) => NewBackupJob(known);
            DockPanel.SetDock(newJob, Dock.Right);
            foot.Children.Add(newJob);
            var tl = Text("Backup tools installed: " + (tools.Count == 0 ? "none found" : string.Join(", ", tools)), 12.5, Theme.Dim);
            tl.VerticalAlignment = VerticalAlignment.Center;
            tl.TextWrapping = TextWrapping.Wrap;
            foot.Children.Add(tl);
            body.Children.Add(foot);
            if (all.Length == 0)
            {
                var hint = Text("ServerPerf looks for systemd timers, cron lines and Incus/LXD snapshot schedules whose name or command mentions a backup tool "
                    + "(restic, borg, borgmatic, kopia, rsnapshot, rsync, rclone, duplicati, duplicity, timeshift, sanoid/syncoid, incus export, and more). "
                    + "Nothing matched on this server.", 13, Theme.Title);
                hint.TextWrapping = TextWrapping.Wrap;
                hint.Margin = new Thickness(0, 10, 0, 0);
                body.Children.Add(hint);
            }
            foreach (var err in Json.Arr(d, "errors"))
            {
                var n = Text(err as string ?? "", 12, Theme.B(Theme.Yellow));
                n.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(n);
            }
            FlowPanel.SetWide(sum, true);
            backupTop.Children.Add(sum);
            // Used / free bars for each disk that holds backup files (server jobs and this PC's restic repos).
            try
            {
                var disksCard = BackupDisksCard(GroupBackupDisks(BackupFolders(jobs), Json.Arr(lastSample, "disks")));
                if (disksCard != null)
                {
                    FlowPanel.SetWide(disksCard, true);
                    backupTop.Children.Add(disksCard);
                }
            }
            catch (Exception) { }   // the bars are extra: never let them break the tab
            var orderCard = OrderCardHolder();
            if (orderCard != null) backupTop.Children.Add(orderCard);

            foreach (var job in jobs.OrderBy(q => Json.Str(q, "result") == "failed" ? 0 : Json.Str(q, "result") == "running" ? 1 : 2).ThenBy(q => Json.Str(q, "name")))
            {
                var c = BackupCard(job);
                FlowPanel.SetWide(c, true);
                backupCards.Children.Add(c);
            }
            foreach (var pc in PcBackupCards())
            {
                FlowPanel.SetWide(pc, true);
                backupCards.Children.Add(pc);
            }
            if (snaps.Count > 0 || Json.Arr(lastSample, "instances").Any(x => Json.Str(x, "source") == "incus" || Json.Str(x, "source") == "lxd"))
            {
                var c = SnapshotTable(snaps);
                FlowPanel.SetWide(c, true);
                backupCards.Children.Add(c);
            }
            if (Flag(d, "root_crontab_hidden"))
            {
                var n = Text("Jobs in root's personal crontab (sudo crontab -e) can't be seen from here; /etc/crontab, /etc/cron.d and timers are.", 12, Theme.Dim);
                n.TextWrapping = TextWrapping.Wrap;
                n.Margin = new Thickness(9, 4, 9, 0);
                FlowPanel.SetWide(n, true);
                backupCards.Children.Add(n);
            }
        }

        /// <summary>The summary row: larger labels and values than the cards' Stats.</summary>
        static UIElement BigStats(params Tuple<string, string, Brush>[] items)
        {
            var g = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(0, 12, 0, 0) };
            foreach (var it in items)
            {
                var sp = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
                sp.Children.Add(Text(it.Item1.ToUpperInvariant(), 13, Theme.Dim, FontWeights.SemiBold));
                var v = Text(it.Item2, 22, it.Item3 ?? Theme.Text, FontWeights.SemiBold);
                v.Margin = new Thickness(0, 4, 0, 0);
                sp.Children.Add(v);
                g.Children.Add(sp);
            }
            return g;
        }

        static string Ago(double unix)
        {
            double sec = Math.Max(0, (DateTime.Now - Fmt.Local(unix)).TotalSeconds);
            return Fmt.Span(sec) + " ago";
        }

        static string In(double unix)
        {
            double sec = Math.Max(0, (Fmt.Local(unix) - DateTime.Now).TotalSeconds);
            return "in " + Fmt.Span(sec);
        }

        static string Clock(double unix)
        {
            var t = Fmt.Local(unix);
            return t.Date == DateTime.Today ? "today " + t.ToString(Fmt.Tf("HH:mm")) : t.Date == DateTime.Today.AddDays(-1) ? "yesterday " + t.ToString(Fmt.Tf("HH:mm"))
                : t.Date == DateTime.Today.AddDays(1) ? "tomorrow " + t.ToString(Fmt.Tf("HH:mm")) : t.ToString(Fmt.Tf("ddd d MMM HH:mm"));
        }

        /// <summary>A label / value row for the detail columns.</summary>
        static TextBlock DetailRow(Panel into, string label, string value, Brush brush = null, string tip = null)
        {
            if (string.IsNullOrEmpty(value)) return null;
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            var l = Text(label.ToUpperInvariant(), 11, Theme.Dim, FontWeights.SemiBold);
            l.Width = 96;
            l.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(l, Dock.Left);
            row.Children.Add(l);
            var v = Text(value, 13.5, brush ?? Theme.Text);
            v.TextTrimming = TextTrimming.CharacterEllipsis;
            v.ToolTip = tip ?? value;
            row.Children.Add(v);
            into.Children.Add(row);
            return v;
        }

        /// <summary>Some of the folder is root-only: count it with the root helper (du) and fill in the real size.</summary>
        async void FillRootSize(string path, TextBlock into)
        {
            string before = into.Text.Replace(" ...", "");
            var r = await Admin(server, "du " + path);
            double? total = Json.Num(r, "total");
            if (IsOk(r) && total != null)
            {
                into.Text = Fmt.Bytes(total);
                into.ToolTip = "Counted with the ServerPerf helper (as root)";
            }
            else
            {
                into.Text = before == "counting" ? "unknown (folder is root-only)" : before;
                into.ToolTip = "Some folders are root-only, and the helper couldn't count them: " + (Json.Str(r, "message") ?? "");
            }
        }

        Border BackupCard(object j)
        {
            string kind = Json.Str(j, "kind"), unit = Json.Str(j, "unit"), name = Json.Str(j, "name") ?? "?";
            var state = BackupState(j);
            var inOrder = kind == "timer" ? Orders.ItemFor(currentOrder, "server", unit) : null;
            if (inOrder != null && state.Item1 == "Paused") state = Tuple.Create(inOrder.Skip ? "Skipped in the order" : "In the order", inOrder.Skip ? Color.FromRgb(0x8b, 0x93, 0x9e) : Theme.Accent);
            var body = new StackPanel();

            // ---- head: name, tool, where it is scheduled, state
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var right = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right };
            right.Children.Add(Text(state.Item1, 18, Theme.B(state.Item2), FontWeights.SemiBold));
            double? ls = Json.Num(j, "last_start");
            if (ls != null)
            {
                var a = Text(Ago(ls.Value), 12, Theme.Dim);
                a.HorizontalAlignment = HorizontalAlignment.Right;
                right.Children.Add(a);
            }
            DockPanel.SetDock(right, Dock.Right);
            head.Children.Add(right);
            var titles = new StackPanel();
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = Theme.B(state.Item2), Margin = new Thickness(0, 1, 9, 0), VerticalAlignment = VerticalAlignment.Center });
            var nt = Text(name, 17, Theme.Text, FontWeights.SemiBold);
            nt.TextTrimming = TextTrimming.CharacterEllipsis;
            nt.ToolTip = name;
            line.Children.Add(nt);
            titles.Children.Add(line);
            var sub = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(19, 5, 0, 0) };
            sub.Children.Add(Badge(Json.Str(j, "tool") ?? "script", Theme.Teal));
            sub.Children.Add(Badge(kind == "timer" ? "systemd timer" : "cron", Theme.Accent));
            if (!string.IsNullOrEmpty(unit)) sub.Children.Add(Text(unit, 12, Theme.Dim));
            if (!string.IsNullOrEmpty(Json.Str(j, "user"))) sub.Children.Add(Text("  ·  runs as " + Json.Str(j, "user"), 12, Theme.Dim));
            titles.Children.Add(sub);
            head.Children.Add(titles);
            body.Children.Add(head);
            if (Json.Str(j, "result") == "running" && kind == "timer" && !string.IsNullOrEmpty(unit))
            {
                var past = Json.Arr(j, "runs").Select(r => Tuple.Create(Json.Num(r, "start") ?? 0, Json.Num(r, "end") ?? 0, Json.Get(r, "ok") is bool && (bool)Json.Get(r, "ok")));
                body.Children.Add(LiveBackupBox(new LiveBackup { Unit = unit, Start = ls ?? NowUnix(), Typical = TypicalDuration(past) }));
            }

            // ---- two columns. Left: when it runs, its run history, the command.
            // Right: where it goes, and what it printed last time.
            var cols = new Grid();
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var whenCol = new StackPanel();
            whenCol.Children.Add(SectionLabel("When"));
            string words = Json.Str(j, "schedule_text"), raw = Json.Str(j, "schedule");
            if (inOrder != null)
                DetailRow(whenCol, "Schedule", OrderPlace(inOrder) + "  ·  started by this PC", Theme.B(Theme.Accent),
                    "Its own timer on the server is paused while it's in the backup order.");
            else DetailRow(whenCol, "Schedule", string.IsNullOrEmpty(words) ? raw : words, null, raw);
            DetailRow(whenCol, "Last run", ls == null ? "not seen yet" : Clock(ls.Value));
            double? le = Json.Num(j, "last_end");
            if (ls != null && le != null && le >= ls) DetailRow(whenCol, "Took", Fmt.Span(le.Value - ls.Value));
            double? nx = Json.Num(j, "next_run");
            DetailRow(whenCol, "Next run", nx == null ? null : Clock(nx.Value) + "  (" + In(nx.Value) + ")");
            if (Json.Str(j, "result") == "failed" && Json.Str(j, "exit_code") != null)
                DetailRow(whenCol, "Exit code", Json.Str(j, "exit_code"), Theme.B(Theme.Red));
            if (kind == "cron") DetailRow(whenCol, "Defined in", Json.Str(j, "source"));

            var runs = Json.Arr(j, "runs");
            whenCol.Children.Add(SectionLabel(kind == "cron" ? "Starts in the last 8 days" : "Runs in the last 30 days", new Thickness(0, 16, 0, 6)));
            if (runs.Length == 0)
            {
                var nr = Text(kind == "cron" ? "No starts found in the journal (reading cron's lines needs the adm group)." : "No runs in the journal yet.", 12.5, Theme.Dim);
                nr.TextWrapping = TextWrapping.Wrap;
                whenCol.Children.Add(nr);
            }
            else whenCol.Children.Add(RunStrip(runs, kind == "cron"));

            string cmd = Json.Str(j, "command");
            if (!string.IsNullOrEmpty(cmd))
            {
                whenCol.Children.Add(SectionLabel("Command", new Thickness(0, 16, 0, 4)));
                whenCol.Children.Add(new TextBlock
                {
                    Text = cmd, FontFamily = new FontFamily("Consolas"), FontSize = 13, Foreground = Theme.Title, ToolTip = cmd,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            Grid.SetColumn(whenCol, 0);
            cols.Children.Add(whenCol);

            var whereCol = new StackPanel();
            whereCol.Children.Add(SectionLabel("Where it goes"));
            var tg = Json.Arr(j, "targets");
            if (tg.Length == 0)
            {
                var nt2 = Text("No destination folder found in its description, command or script.", 12.5, Theme.Dim);
                nt2.TextWrapping = TextWrapping.Wrap;
                whereCol.Children.Add(nt2);
            }
            foreach (var t in tg)
            {
                string path = Json.Str(t, "path");
                double? size = Json.Num(t, "size"), free = Json.Num(t, "disk_free"), total = Json.Num(t, "disk_total");
                bool partial = Flag(t, "size_partial") || (Json.Get(t, "readable") is bool && !(bool)Json.Get(t, "readable"));
                DetailRow(whereCol, "Folder", path);
                var sizeText = DetailRow(whereCol, "Size", size == null && !partial ? "too big to count quickly"
                    : partial ? (size > 0 ? "at least " + Fmt.Bytes(size) : "counting") + " ..." : Fmt.Bytes(size));
                if (partial && sizeText != null) FillRootSize(path, sizeText);
                if (Json.Num(t, "copies") != null)
                    DetailRow(whereCol, "Copies", Fmt.Num(Json.Num(t, "copies"), "0") + "  ·  newest " + Json.Str(Json.Get(t, "newest"), "name")
                        + "  ·  oldest " + Json.Str(Json.Get(t, "oldest"), "name"));
                else if (Json.Num(t, "modified") != null)
                    DetailRow(whereCol, "Changed", Clock(Json.Num(t, "modified").Value));
                if (total > 0)
                {
                    double usedPct = (total.Value - (free ?? 0)) / total.Value * 100;
                    var drow = new DockPanel { Margin = new Thickness(0, 4, 0, 8) };
                    var dl = Text("DISK", 11, Theme.Dim, FontWeights.SemiBold);
                    dl.Width = 96;
                    DockPanel.SetDock(dl, Dock.Left);
                    drow.Children.Add(dl);
                    var dv = Text(Fmt.Bytes(free) + " free of " + Fmt.Bytes(total), 12.5, Theme.Title);
                    dv.Margin = new Thickness(10, 0, 0, 0);
                    DockPanel.SetDock(dv, Dock.Right);
                    drow.Children.Add(dv);
                    drow.Children.Add(MakeBar(usedPct, 7));
                    whereCol.Children.Add(drow);
                }
            }

            var output = Json.Arr(j, "output").Select(x => x as string).Where(x => x != null).ToList();
            whereCol.Children.Add(SectionLabel("Last run's output", new Thickness(0, 16, 0, 6)));
            if (output.Count == 0)
                whereCol.Children.Add(Text(kind == "timer" ? "It printed nothing last time." : "Cron output isn't kept in the journal.", 12.5, Theme.Dim));
            else
                whereCol.Children.Add(new TextBox
                {
                    Text = string.Join(Environment.NewLine, output), IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12,
                    TextWrapping = TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 190,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Theme.ChartBack, Foreground = Theme.Text,
                    BorderBrush = Theme.CardEdge, Padding = new Thickness(8),
                });
            Grid.SetColumn(whereCol, 2);
            cols.Children.Add(whereCol);
            body.Children.Add(cols);

            var buttons = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
            if (kind == "timer" && !string.IsNullOrEmpty(unit))
            {
                var run = SmallButton("Run now", "Start " + unit + " now, outside its schedule");
                run.Tag = "on";
                run.IsEnabled = Json.Str(j, "result") != "running";
                run.Click += (s, e) => RunBackupNow(unit, name);
                buttons.Children.Add(run);
                AddBackupControls(buttons, j);
                var logs = SmallButton("Full log", "Recent journal lines for " + unit);
                logs.Click += (s, e) => ShowLogs(unit);
                buttons.Children.Add(logs);
            }
            if (kind == "cron")
            {
                var t = Text("Cron jobs run on their own schedule; open a terminal (>_) to run one by hand.", 12, Theme.Dim);
                t.VerticalAlignment = VerticalAlignment.Center;
                buttons.Children.Add(t);
            }
            body.Children.Add(buttons);
            string folded = inOrder != null ? OrderPlace(inOrder) : nx != null ? "Next run " + Clock(nx.Value) + " (" + In(nx.Value) + ")" : null;
            if (ls != null) folded = "Last run " + Clock(ls.Value) + (folded != null ? "  ·  " + folded : "");
            MakeFoldable(body, head, titles, BackupCardKey(j), folded ?? "Not run yet");
            return Card(body, new Thickness(20, 16, 20, 16));
        }

        static TextBlock SectionLabel(string text, Thickness? margin = null)
        {
            var t = Text(text.ToUpperInvariant(), 11.5, Theme.B(Theme.Accent), FontWeights.SemiBold);
            t.Margin = margin ?? new Thickness(0, 0, 0, 6);
            return t;
        }

        /// <summary>One bar per run, oldest left: green ok, red failed, grey unknown; taller = took longer.</summary>
        static UIElement RunStrip(object[] runs, bool startsOnly)
        {
            var panel = new StackPanel();
            var strip = new StackPanel { Orientation = Orientation.Horizontal, Height = 40 };
            double longest = runs.Select(r => (Json.Num(r, "end") ?? 0) - (Json.Num(r, "start") ?? 0)).DefaultIfEmpty(0).Max();
            int ok = 0, bad = 0;
            double sumDur = 0; int nDur = 0;
            foreach (var r in runs)
            {
                double? st = Json.Num(r, "start"), en = Json.Num(r, "end");
                object okv = Json.Get(r, "ok");
                Color c = okv is bool ? ((bool)okv ? Theme.Green : Theme.Red) : (en == null && !startsOnly ? Theme.Accent : Color.FromRgb(0x8b, 0x93, 0x9e));
                if (okv is bool) { if ((bool)okv) ok++; else bad++; }
                double dur = st != null && en != null ? en.Value - st.Value : 0;
                if (dur > 0) { sumDur += dur; nDur++; }
                double h = longest > 0 && dur > 0 ? 10 + 30 * dur / longest : 24;
                var bar = new Border
                {
                    Width = 14, Height = h, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Bottom,
                    Background = Theme.B(c),
                    ToolTip = (st == null ? "?" : Fmt.Local(st.Value).ToString(Fmt.Tf("ddd d MMM HH:mm"))) + (dur > 0 ? "  ·  took " + Fmt.Span(dur) : "")
                        + (okv is bool ? ((bool)okv ? "  ·  succeeded" : "  ·  FAILED") : ""),
                };
                strip.Children.Add(bar);
            }
            panel.Children.Add(strip);
            var parts = new List<string> { runs.Length + " run" + (runs.Length == 1 ? "" : "s") };
            if (ok + bad > 0) parts.Add(ok + " ok" + (bad > 0 ? ", " + bad + " failed" : ""));
            if (nDur > 0) parts.Add("usually takes " + Fmt.Span(sumDur / nDur));
            var cap = Text(string.Join("  ·  ", parts), 12, Theme.Dim);
            cap.Margin = new Thickness(0, 6, 0, 0);
            panel.Children.Add(cap);
            return panel;
        }

        /// <summary>All automatic snapshot schedules in one table.</summary>
        Border SnapshotTable(List<object> snaps)
        {
            StackPanel body;
            int total = snaps.Sum(q => (int)(Json.Num(q, "count") ?? 0));
            var card = TitledCard("Automatic snapshots", total + " snapshot" + (total == 1 ? "" : "s"), Theme.Teal, out body,
                "Incus / LXD take these by themselves (snapshots.schedule). They live on the same disk as the instance, so they guard against mistakes, not disk failure.");
            var g = new Grid();
            string[] heads = { "Instance", "Schedule", "Keeps", "Count", "Newest", "Next", "State", "" };
            double[] widths = { 2.1, 2.2, 0.9, 0.7, 1.4, 1.4, 2.0, 2.0 };
            foreach (var w in widths) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int k = 0; k < heads.Length; k++)
            {
                var h = Text(heads[k].ToUpperInvariant(), 11, Theme.Dim, FontWeights.SemiBold);
                h.Margin = new Thickness(0, 0, 8, 6);
                Grid.SetColumn(h, k);
                g.Children.Add(h);
            }
            int row = 1;
            foreach (var q in snaps.OrderBy(x => Json.Str(x, "instance")))
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                string inst = Json.Str(q, "instance"), src = Json.Str(q, "source") ?? "incus";
                double? newest = Json.Num(q, "last_start"), nx = Json.Num(q, "next_run");
                string stateText; Color stateColor;
                if (Flag(q, "paused")) { stateText = "Paused (stopped)"; stateColor = Color.FromRgb(0x8b, 0x93, 0x9e); }
                else if (Flag(q, "missed")) { stateText = "Missed the last one"; stateColor = Theme.Yellow; }
                else if (newest == null) { stateText = "None yet"; stateColor = Color.FromRgb(0x8b, 0x93, 0x9e); }
                else { stateText = "On schedule"; stateColor = Theme.Green; }

                var nameCell = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                nameCell.Children.Add(Badge(Json.Str(q, "type") == "vm" ? "VM" : "CT", Json.Str(q, "type") == "vm" ? Theme.Purple : Theme.Teal));
                var nt = Text(inst, 13.5, Theme.Text, FontWeights.SemiBold);
                nt.TextTrimming = TextTrimming.CharacterEllipsis;
                nt.ToolTip = inst;
                nameCell.Children.Add(nt);
                var stCell = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                stCell.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = Theme.B(stateColor), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
                var stText = Text(stateText, 12.5, Theme.B(stateColor));
                if (Flag(q, "paused")) stText.ToolTip = "The instance is stopped, and Incus only snapshots running instances unless snapshots.schedule.stopped is true";
                stCell.Children.Add(stText);
                var btn = new StackPanel { Orientation = Orientation.Horizontal };
                var sb = SmallButton("Snapshots", "Take, restore or delete snapshots of " + inst);
                sb.Click += (s, e) => ShowSnapshots(inst, src);
                btn.Children.Add(sb);
                var row0 = q;
                var eb = SmallButton("Edit", "Change how often, how long they're kept, and whether to snapshot while stopped");
                eb.Click += (s, e) => EditSnapshotSchedule(inst, src, row0);
                btn.Children.Add(eb);

                string expiry = Json.Str(q, "expiry");
                UIElement[] cells =
                {
                    nameCell,
                    Cell(Json.Str(q, "schedule_text"), Json.Str(q, "schedule_raw")),
                    Cell(string.IsNullOrEmpty(expiry) ? "forever" : expiry, "snapshots.expiry"),
                    Cell(Fmt.Num(Json.Num(q, "count"), "0"), Json.Num(q, "oldest") != null ? "oldest " + Clock(Json.Num(q, "oldest").Value) : null),
                    Cell(newest == null ? "-" : Ago(newest.Value), newest == null ? null : Clock(newest.Value)),
                    Cell(nx == null ? "-" : In(nx.Value), nx == null ? null : Clock(nx.Value)),
                    stCell, btn,
                };
                for (int k = 0; k < cells.Length; k++)
                {
                    var fe = (FrameworkElement)cells[k];
                    fe.Margin = new Thickness(0, 6, 8, 6);
                    Grid.SetColumn(fe, k);
                    Grid.SetRow(fe, row);
                    g.Children.Add(fe);
                }
                var line = new Border { BorderBrush = Theme.GridLine, BorderThickness = new Thickness(0, 1, 0, 0), IsHitTestVisible = false };
                Grid.SetRow(line, row);
                Grid.SetColumnSpan(line, heads.Length);
                g.Children.Add(line);
                row++;
            }
            body.Children.Add(g);
            var add = SmallButton("Add automatic snapshots...", "Give another Incus/LXD instance a snapshot schedule");
            add.HorizontalAlignment = HorizontalAlignment.Left;
            add.Margin = new Thickness(0, 10, 0, 0);
            var have = new HashSet<string>(snaps.Select(x => Json.Str(x, "instance")));
            add.Click += (s, e) => EditSnapshotSchedule(null, "incus", null,
                Json.Arr(lastSample, "instances").Where(x => (Json.Str(x, "source") == "incus" || Json.Str(x, "source") == "lxd") && !have.Contains(Json.Str(x, "name")))
                    .Select(x => Json.Str(x, "name")).ToList());
            body.Children.Add(add);
            if (snaps.Any(q => Flag(q, "paused")))
            {
                var n = Text("Stopped instances get no automatic snapshots unless snapshots.schedule.stopped is true.", 12, Theme.Dim);
                n.Margin = new Thickness(0, 8, 0, 0);
                n.TextWrapping = TextWrapping.Wrap;
                body.Children.Add(n);
            }
            return card;
        }

        static TextBlock Cell(string text, string tip)
        {
            var t = Text(text ?? "", 13, Theme.Title);
            t.VerticalAlignment = VerticalAlignment.Center;
            t.TextTrimming = TextTrimming.CharacterEllipsis;
            t.ToolTip = tip ?? text;
            return t;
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

        string BackupCardKey(object j)
        {
            return "srv|" + server + "|" + (Json.Str(j, "unit") ?? Json.Str(j, "id") ?? Json.Str(j, "name"));
        }

        /// <summary>Fold a job card down to its title row plus one line (last run, next run). Click the title row
        /// to fold or unfold; remembered per card in app-settings.json. A running backup's progress box stays visible.</summary>
        void MakeFoldable(StackPanel body, DockPanel head, StackPanel titles, string key, string foldedLine)
        {
            var details = new StackPanel();
            foreach (var c in body.Children.Cast<UIElement>().ToList())
            {
                if (c == head || (c is Border && ((Border)c).Tag as string == "live")) continue;
                body.Children.Remove(c);
                details.Children.Add(c);
            }
            body.Children.Add(details);
            var line = Text(foldedLine, 12.5, Theme.Title);
            line.Margin = new Thickness(19, 6, 0, 0);
            line.ToolTip = foldedLine;
            titles.Children.Add(line);
            var chevron = Text("", 13, Theme.Dim);
            chevron.Width = 18;
            chevron.VerticalAlignment = VerticalAlignment.Top;
            chevron.Margin = new Thickness(0, 4, 4, 0);
            DockPanel.SetDock(chevron, Dock.Left);
            head.Children.Insert(0, chevron);
            head.Background = Brushes.Transparent;   // so the whole row takes clicks
            head.Cursor = System.Windows.Input.Cursors.Hand;
            double bottom = head.Margin.Bottom;
            Action apply = () =>
            {
                bool f = settings.CollapsedBackups.Contains(key);
                details.Visibility = f ? Visibility.Collapsed : Visibility.Visible;
                line.Visibility = f ? Visibility.Visible : Visibility.Collapsed;
                chevron.Text = f ? "▶" : "▼";
                head.ToolTip = f ? "Click to show the details" : "Click to fold this backup to one line";
                head.Margin = new Thickness(head.Margin.Left, head.Margin.Top, head.Margin.Right, f ? 0 : bottom);
            };
            head.MouseLeftButtonUp += (s, e) =>
            {
                if (!settings.CollapsedBackups.Remove(key)) settings.CollapsedBackups.Add(key);
                settings.Save();
                apply();
            };
            apply();
        }
    }
}
