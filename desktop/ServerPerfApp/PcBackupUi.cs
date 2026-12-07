using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WinForms = System.Windows.Forms;

namespace ServerPerf
{
    /// <summary>Backups tab: this PC backed up to the server (restic over SFTP, run by Task Scheduler).</summary>
    partial class MainWindow
    {
        static readonly Regex PcNameRe = new Regex(@"^[a-z0-9][a-z0-9-]{0,39}$");

        /// <summary>Cards for this PC's backup jobs to the current server.</summary>
        IEnumerable<Border> PcBackupCards()
        {
            foreach (var j in PcBackup.Load().Where(x => x.Server == server))
                yield return PcJobCard(j);
        }

        static string WordsText(string words)
        {
            var w = (words ?? "").Split(' ');
            switch (w[0])
            {
                case "hourly": return "Every hour";
                case "every": return "Every " + (w.Length > 1 ? w[1].TrimEnd('h') : "?") + " hours";
                case "daily": return "Every day at " + (w.Length > 1 ? w[1] : "");
                case "weekdays": return "Weekdays at " + (w.Length > 1 ? w[1] : "");
                case "weekly": return "Every " + (w.Length > 2 ? char.ToUpper(w[1][0]) + w[1].Substring(1) : "") + " at " + (w.Length > 2 ? w[2] : "");
                case "monthly": return "On day " + (w.Length > 1 ? w[1] : "") + " of every month at " + (w.Length > 2 ? w[2] : "");
            }
            return words;
        }

        Border PcJobCard(PcJob j)
        {
            var st = PcBackup.Status(j.Name);
            var inOrder = Orders.ItemFor(currentOrder, "pc", j.Name);
            var task = inOrder != null ? PcBackup.TaskStateOf(Orders.TaskName(j.Server)) : PcBackup.TaskState(j.Name);
            var last = st.Runs.LastOrDefault();
            bool paused = task != null && !task.Item1 || inOrder != null && inOrder.Skip;
            string state; Color color;
            if (st.Running && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - st.RunningSince < 12 * 3600) { state = "Running"; color = Theme.Accent; }
            else if (task == null) { state = "No schedule"; color = Theme.Yellow; }
            else if (paused) { state = "Paused"; color = Color.FromRgb(0x8b, 0x93, 0x9e); }
            else if (last == null) { state = "Not run yet"; color = Color.FromRgb(0x8b, 0x93, 0x9e); }
            else if (last.Ok) { state = "Succeeded"; color = Theme.Green; }
            else { state = "Failed"; color = Theme.Red; }

            var body = new StackPanel();
            var head = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var right = new StackPanel();
            right.Children.Add(Text(state, 18, Theme.B(color), FontWeights.SemiBold));
            if (last != null)
            {
                var a = Text(Ago(last.Start), 12, Theme.Dim);
                a.HorizontalAlignment = HorizontalAlignment.Right;
                right.Children.Add(a);
            }
            DockPanel.SetDock(right, Dock.Right);
            head.Children.Add(right);
            var titles = new StackPanel();
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = Theme.B(color), Margin = new Thickness(0, 1, 9, 0), VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(Text(j.Name, 17, Theme.Text, FontWeights.SemiBold));
            titles.Children.Add(line);
            var sub = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(19, 5, 0, 0) };
            sub.Children.Add(Badge("restic", Theme.Teal));
            sub.Children.Add(Badge("Windows Task Scheduler", Theme.Accent));
            sub.Children.Add(Text("this PC (" + Environment.MachineName + ") to the server  ·  versioned, encrypted, only changes are sent", 12, Theme.Dim));
            titles.Children.Add(sub);
            head.Children.Add(titles);
            body.Children.Add(head);
            if (state == "Running")
                body.Children.Add(LiveBackupBox(new LiveBackup
                {
                    Pc = true, PcName = j.Name, Start = st.RunningSince,
                    Typical = TypicalDuration(st.Runs.Select(r => Tuple.Create((double)r.Start, (double)r.End, r.Ok))),
                }));

            var cols = new Grid();
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var whenCol = new StackPanel();
            whenCol.Children.Add(SectionLabel("When"));
            if (inOrder != null) DetailRow(whenCol, "Schedule", OrderPlace(inOrder) + (paused ? " (paused)" : ""), Theme.B(Theme.Accent));
            else DetailRow(whenCol, "Schedule", WordsText(j.Schedule) + (paused ? " (paused)" : ""));
            DetailRow(whenCol, "Last run", last == null ? "not yet" : Clock(last.Start));
            if (last != null && last.End >= last.Start) DetailRow(whenCol, "Took", Fmt.Span(last.End - last.Start));
            if (task != null && task.Item2 != null && !paused)
                DetailRow(whenCol, "Next run", (inOrder != null ? "order starts " : "") + Clock(new DateTimeOffset(task.Item2.Value).ToUnixTimeSeconds())
                    + "  (if the PC is on; otherwise as soon as it is)");
            if (last != null && !last.Ok) DetailRow(whenCol, "Error", last.Message, Theme.B(Theme.Red));
            whenCol.Children.Add(SectionLabel("Runs", new Thickness(0, 16, 0, 6)));
            if (st.Runs.Count == 0) whenCol.Children.Add(Text("No runs yet.", 12.5, Theme.Dim));
            else
            {
                var runs = st.Runs.Skip(Math.Max(0, st.Runs.Count - 30)).Select(r => (object)new Dictionary<string, object>
                    { { "start", (double)r.Start }, { "end", (double)r.End }, { "ok", r.Ok } }).ToArray();
                whenCol.Children.Add(RunStrip(runs, false));
            }
            whenCol.Children.Add(SectionLabel("Folders on this PC", new Thickness(0, 16, 0, 4)));
            foreach (var f in j.Folders)
            {
                var ft = Text(f, 13, Theme.Title);
                ft.TextTrimming = TextTrimming.CharacterEllipsis;
                whenCol.Children.Add(ft);
            }
            Grid.SetColumn(whenCol, 0);
            cols.Children.Add(whenCol);

            var whereCol = new StackPanel();
            whereCol.Children.Add(SectionLabel("Where it goes"));
            DetailRow(whereCol, "Server", j.Server);
            DetailRow(whereCol, "Folder", j.RepoPath);
            if (st.RepoSize > 0) DetailRow(whereCol, "Stored", Fmt.Bytes(st.RepoSize) + " (compressed, all versions)");
            if (st.TotalBytes > 0) DetailRow(whereCol, "PC data", Fmt.Bytes(st.TotalBytes) + " in " + st.TotalFiles.ToString("N0") + " files");
            if (last != null && last.Ok) DetailRow(whereCol, "Last run", st.FilesNew.ToString("N0") + " new, " + st.FilesChanged.ToString("N0") + " changed, " + Fmt.Bytes(st.DataAdded) + " sent");
            DetailRow(whereCol, "Versions", st.Snapshots + " kept  ·  rules: last 3, " + j.KeepDaily + " daily, " + j.KeepWeekly + " weekly, " + j.KeepMonthly + " monthly");
            whereCol.Children.Add(SectionLabel("Last run's output", new Thickness(0, 16, 0, 6)));
            if (st.Output.Count == 0) whereCol.Children.Add(Text("Nothing yet.", 12.5, Theme.Dim));
            else
                whereCol.Children.Add(new TextBox
                {
                    Text = string.Join(Environment.NewLine, st.Output.Skip(Math.Max(0, st.Output.Count - 12))), IsReadOnly = true,
                    FontFamily = new FontFamily("Consolas"), FontSize = 12, TextWrapping = TextWrapping.NoWrap, MaxHeight = 190,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge, Padding = new Thickness(8),
                });
            Grid.SetColumn(whereCol, 2);
            cols.Children.Add(whereCol);
            body.Children.Add(cols);

            var buttons = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
            var run = SmallButton("Run now", "Back up this PC now");
            run.Tag = "on";
            run.IsEnabled = state != "Running";
            run.Click += async (s, e) =>
            {
                PcBackup.RunNow(j.Name);
                await Task.Delay(1500);
                LoadBackups();
            };
            buttons.Children.Add(run);
            var pause = SmallButton(paused ? "Resume schedule" : "Pause schedule");
            if (inOrder != null) pause = SmallButton(inOrder.Skip ? "Include in the order" : "Skip in the order",
                inOrder.Skip ? "Run it in its turn again" : "Leave it in its place in the order, but don't run it until you include it again");
            pause.IsEnabled = task != null || inOrder != null;
            pause.Click += (s, e) =>
            {
                if (inOrder != null)
                {
                    var o = Orders.For(j.Server);
                    var it = Orders.ItemFor(o, "pc", j.Name);
                    if (it != null) { it.Skip = !it.Skip; currentOrder = o; SaveOrder(o); }
                    LoadBackups();
                    return;
                }
                try { PcBackup.Schtasks("/Change /TN " + PcBackup.Quote(PcBackup.TaskName(j.Name)) + (paused ? " /ENABLE" : " /DISABLE")); }
                catch (Exception ex) { Tell(ex.Message, "PC backup"); }
                LoadBackups();
            };
            buttons.Children.Add(pause);
            var sched = SmallButton("Change...", "Folders, schedule and how many versions to keep");
            sched.Click += (s, e) => EditPcBackup(j);
            buttons.Children.Add(sched);
            var restore = SmallButton("Restore files...", "Get files back from any kept version");
            restore.Click += (s, e) => ShowPcRestore(j);
            buttons.Children.Add(restore);
            var pw = SmallButton("Show password", "The key to these backups; keep a copy somewhere safe");
            pw.Click += (s, e) => ShowPcPassword(j);
            buttons.Children.Add(pw);
            var logb = SmallButton("Full log", "Open the log file on this PC");
            logb.Click += (s, e) => { try { System.Diagnostics.Process.Start("notepad.exe", PcBackup.Quote(PcBackup.LogFile(j.Name))); } catch (Exception) { } };
            buttons.Children.Add(logb);
            var rm = SmallButton("Remove job", "Stop backing up this PC (the backups on the server stay)");
            rm.Tag = "danger";
            rm.Click += (s, e) =>
            {
                if (!Confirm("Remove the PC backup job " + j.Name + "?\n\nIt stops running. The backups already on the server stay in " + j.RepoPath
                    + "; you'd need the password to use them.", "Remove PC backup", null, "Remove")) return;
                try { PcBackup.Schtasks("/Delete /TN " + PcBackup.Quote(PcBackup.TaskName(j.Name)) + " /F"); } catch (Exception) { }
                var all = PcBackup.Load();
                all.RemoveAll(x => x.Name == j.Name && x.Server == j.Server);
                PcBackup.Save(all);
                var ord = Orders.For(j.Server);
                if (ord != null && ord.Items.RemoveAll(x => x.Kind == "pc" && x.Name == j.Name) > 0)
                {
                    if (ord.Items.Count > 0) ord.Items[0].WaitMin = 0;
                    try { Orders.Save(ord); } catch (Exception) { }
                }
                LoadBackups();
            };
            buttons.Children.Add(rm);
            body.Children.Add(buttons);
            string folded = last == null ? "Not run yet" : "Last run " + Clock(last.Start) + (last.Ok ? "" : " (failed)");
            if (inOrder != null) folded += "  ·  " + OrderPlace(inOrder);
            if (task != null && task.Item2 != null && !paused) folded += "  ·  next " + (inOrder != null ? "order starts " : "") + Clock(new DateTimeOffset(task.Item2.Value).ToUnixTimeSeconds());
            MakeFoldable(body, head, titles, PcCardKey(j), folded);
            return Card(body, new Thickness(20, 16, 20, 16));
        }

        void ShowPcPassword(PcJob j)
        {
            string pw;
            try { pw = PcBackup.Unprotect(j.PasswordEnc); } catch (Exception e) { Tell("Can't read the password: " + e.Message, "PC backup"); return; }
            var box = new StackPanel();
            var t = Text("This password unlocks the backups of this PC. The app keeps it encrypted for your Windows account only. "
                + "If this PC dies, you need it to restore from the server, so save a copy in your password manager or on paper.", 13, Theme.Title);
            t.TextWrapping = TextWrapping.Wrap;
            box.Children.Add(t);
            box.Children.Add(CommandBox(pw));
            var details = Text("Repository: " + PcBackup.Repo(j), 12, Theme.Dim);
            details.TextWrapping = TextWrapping.Wrap;
            box.Children.Add(details);
            FormDialog("Backup password - " + j.Name, box, () => { try { Clipboard.SetText(pw); } catch (Exception) { } return null; }, null, "Copy and close", 560);
        }

        /// <summary>Set up (job == null) or change a PC backup job.</summary>
        void EditPcBackup(PcJob existing)
        {
            bool isNew = existing == null;
            var job = existing ?? new PcJob
            {
                Name = Regex.Replace(Environment.MachineName.ToLowerInvariant(), "[^a-z0-9-]", "-").Trim('-'),
                Server = server,
                Folders = new List<string> { Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) }
                    .Where(Directory.Exists).ToList(),
            };
            if (job.Name.Length == 0) job.Name = "pc";
            string defaultDest = null;
            if (isNew)
            {
                var known = Json.Arr(lastBackups, "jobs").SelectMany(q => Json.Arr(q, "targets")).Select(x => Json.Str(x, "path")).FirstOrDefault(x => x != null);
                defaultDest = (known ?? "/mnt/backups").TrimEnd('/') + "/pc-" + job.Name;
            }
            var name = new TextBox { Text = job.Name, Width = 220, HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = isNew };
            var dest = new TextBox { Text = isNew ? defaultDest : job.RepoPath, IsEnabled = isNew };
            var folders = new ListBox { Height = 110, Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge };
            foreach (var f in job.Folders) folders.Items.Add(f);
            var fbtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var addF = SmallButton("Add folder...");
            addF.Click += (s, e) =>
            {
                using (var d = new WinForms.FolderBrowserDialog { Description = "Pick a folder to back up", ShowNewFolderButton = false })
                    if (d.ShowDialog() == WinForms.DialogResult.OK && !folders.Items.Contains(d.SelectedPath)) folders.Items.Add(d.SelectedPath);
            };
            var remF = SmallButton("Remove");
            remF.Click += (s, e) => { if (folders.SelectedItem != null) folders.Items.Remove(folders.SelectedItem); };
            fbtns.Children.Add(addF);
            fbtns.Children.Add(remF);
            var fpanel = new StackPanel();
            fpanel.Children.Add(folders);
            fpanel.Children.Add(fbtns);
            var excludes = new TextBox { Text = string.Join("; ", job.Excludes.Count > 0 || !isNew ? job.Excludes : new List<string> { "*.tmp", "node_modules", "$RECYCLE.BIN" }) };
            var picker = new SchedulePicker(false, job.Schedule);
            var order = Orders.For(server);
            bool wasIn = !isNew && Orders.ItemFor(order, "pc", job.Name) != null;
            var inOrderBox = new CheckBox
            {
                Content = "In the backup order: runs in its turn, after the others are done", IsChecked = isNew || wasIn,
                Foreground = Theme.Text, Margin = new Thickness(0, 0, 0, 8),
            };
            var runsPanel = new StackPanel();
            runsPanel.Children.Add(inOrderBox);
            runsPanel.Children.Add(picker.Panel);
            Action syncRuns = () => picker.Panel.IsEnabled = inOrderBox.IsChecked != true;
            inOrderBox.Checked += (s, e) => syncRuns();
            inOrderBox.Unchecked += (s, e) => syncRuns();
            syncRuns();
            var keepRow = new StackPanel { Orientation = Orientation.Horizontal };
            Func<int, TextBox> num = v => new TextBox { Text = v.ToString(), Width = 44, Margin = new Thickness(0, 0, 6, 0) };
            var kd = num(job.KeepDaily); var kw = num(job.KeepWeekly); var km = num(job.KeepMonthly);
            keepRow.Children.Add(kd); keepRow.Children.Add(Text("daily  ", 13, Theme.Dim));
            keepRow.Children.Add(kw); keepRow.Children.Add(Text("weekly  ", 13, Theme.Dim));
            keepRow.Children.Add(km); keepRow.Children.Add(Text("monthly", 13, Theme.Dim));

            var box = new StackPanel();
            if (isNew)
            {
                var intro = Text("Backs up folders on this PC to the server with restic, over your SSH key. Backups are encrypted and versioned: "
                    + "only changes are sent, and you can restore any kept version. Windows Task Scheduler runs it while you're logged in, "
                    + "and catches up after the PC was off or asleep.", 12.5, Theme.Dim);
                intro.TextWrapping = TextWrapping.Wrap;
                intro.Margin = new Thickness(0, 0, 0, 8);
                box.Children.Add(intro);
            }
            box.Children.Add(FormRow("Name", name, isNew ? "Lowercase letters, digits and dashes" : null));
            box.Children.Add(FormRow("Folders", fpanel));
            box.Children.Add(FormRow("Skip", excludes, "Patterns to leave out, separated by ;  (a folder with a .nobackup file is skipped too)"));
            box.Children.Add(FormRow("Server folder", dest, isNew ? "Made for you if needed, owned by " + (server ?? "").Split('@')[0] + ". Another disk than the PC's data is best." : null));
            box.Children.Add(FormRow("Runs", runsPanel, "Backups in the order never run at the same time (they share the server). "
                + "Untick to give it its own time instead (this PC's clock)."));
            box.Children.Add(FormRow("Keep", keepRow, "The last 3 runs are always kept, plus this many daily, weekly and monthly versions."));
            int d0 = 0, w0 = 0, m0 = 0;
            string words = null;
            bool ok = FormDialog(isNew ? "Back up this PC" : "PC backup - " + job.Name, box, () =>
            {
                if (!PcNameRe.IsMatch(name.Text.Trim())) return "Name: lowercase letters, digits and dashes.";
                if (folders.Items.Count == 0) return "Add at least one folder.";
                if (!ServerPathRe.IsMatch(dest.Text.Trim()) || dest.Text.Trim().Length < 3) return "Server folder: a full path like /mnt/backups/pc (letters, digits, . _ - only).";
                if (!int.TryParse(kd.Text, out d0) || !int.TryParse(kw.Text, out w0) || !int.TryParse(km.Text, out m0) || d0 < 0 || w0 < 0 || m0 < 0 || d0 + w0 + m0 > 400)
                    return "Keep: whole numbers.";
                var v = picker.Value;
                if (v.StartsWith("!")) return v.Substring(1);
                words = v;
                if (isNew && PcBackup.Load().Any(x => x.Name == name.Text.Trim())) return "There's already a PC backup called " + name.Text.Trim() + ".";
                return null;
            }, null, isNew ? "Set up" : "Save", 680);
            if (!ok) return;
            job.Name = name.Text.Trim();
            job.RepoPath = dest.Text.Trim().TrimEnd('/');
            job.Folders = folders.Items.Cast<string>().ToList();
            job.Excludes = excludes.Text.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            job.Schedule = words;
            job.KeepDaily = d0; job.KeepWeekly = w0; job.KeepMonthly = m0;
            bool wantIn = inOrderBox.IsChecked == true;
            job.OwnSchedule = !wantIn;
            if (isNew) SetUpPcBackup(job);
            else
            {
                var all = PcBackup.Load();
                int i = all.FindIndex(x => x.Name == job.Name && x.Server == job.Server);
                if (i >= 0) all[i] = job; else all.Add(job);
                PcBackup.Save(all);
                if (!wantIn)
                {
                    try { PcBackup.InstallTask(job); } catch (Exception e) { Tell("Couldn't update the schedule: " + e.Message, "PC backup"); }
                    if (wasIn && order != null)
                    {
                        order.Items.RemoveAll(x => x.Kind == "pc" && x.Name == job.Name);
                        if (order.Items.Count > 0) order.Items[0].WaitMin = 0;
                        try { Orders.Save(order); } catch (Exception) { }
                    }
                }
                // Joining the order happens in Orders.Ensure when the tab redraws (it also removes the job's own task).
                LoadBackups();
            }
        }

        /// <summary>First-time setup: restic, server folder, repository, schedule; shows the password.</summary>
        async void SetUpPcBackup(PcJob job)
        {
            string srv = server;
            var win = ToolWindow("Setting up the PC backup", 760, 420);
            var log = new TextBox
            {
                IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12.5, Margin = new Thickness(14),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge,
                Padding = new Thickness(8), TextWrapping = TextWrapping.Wrap,
            };
            win.Content = log;
            win.Show();
            Action<string> say = l => Dispatcher.BeginInvoke(new Action(() => { log.AppendText(l + Environment.NewLine); log.ScrollToEnd(); }));
            string password = PcBackup.NewPassword();
            try
            {
                await Task.Run(() => PcBackup.EnsureRestic(say));
                say("Preparing " + job.RepoPath + " on " + srv + " ...");
                var r = await Admin(srv, "user-dir " + job.RepoPath);
                if (!IsOk(r))
                {
                    string m = Json.Str(r, "message") ?? "";
                    if (m.Contains("unknown action")) m = "The server helper is too old. Update the server first:\n" + string.Format(ServerUpdateCmd, srv);
                    throw new Exception(m);
                }
                say(Json.Str(r, "message"));
                job.PasswordEnc = PcBackup.Protect(password);
                say("Creating the encrypted repository ...");
                var initOut = new List<string>();
                int code = await Task.Run(() => PcBackup.RunRestic(job, "init", l => { initOut.Add(l); say(l); }, password));
                if (code != 0)
                {
                    if (initOut.Any(l => l.Contains("already initialized") || l.Contains("already exists")))
                    {
                        string old = DarkWindow.Input(win, "There's already a restic backup in " + job.RepoPath + ".\n\nEnter its password to keep using it:", "ServerPerf - Existing backup", "", "Use it");
                        if (string.IsNullOrEmpty(old)) throw new Exception("cancelled");
                        password = old;
                        job.PasswordEnc = PcBackup.Protect(password);
                        int c2 = await Task.Run(() => PcBackup.RunRestic(job, "cat config", l => { }, password));
                        if (c2 != 0) throw new Exception("that password doesn't open it");
                    }
                    else throw new Exception("restic init failed (exit " + code + ")");
                }
                var all = PcBackup.Load();
                all.RemoveAll(x => x.Name == job.Name);
                all.Add(job);
                PcBackup.Save(all);
                bool scheduled = false;
                if (!job.OwnSchedule)
                {
                    say("Adding it to the backup order ...");
                    bool migrated; string err;
                    var o = Orders.Ensure(srv, out migrated, out err);
                    scheduled = o != null && Orders.ItemFor(o, "pc", job.Name) != null && err == null;
                    if (scheduled) say("It runs in turn #" + (o.Items.FindIndex(x => x.Kind == "pc" && x.Name == job.Name) + 1) + " of the order, which starts "
                        + WordsText(o.Schedule).ToLowerInvariant() + ".");
                    else if (err != null) say(err);
                }
                if (!scheduled)
                {
                    say("Scheduling it in Windows Task Scheduler ...");
                    PcBackup.InstallTask(job);
                }
                say("Done.");
            }
            catch (Exception e)
            {
                say("Setup failed: " + e.Message);
                return;
            }
            win.Close();
            ShowPcPassword(job);
            if (Confirm("Run the first backup now?\n\nThe first one sends everything, so it can take a while. Later ones only send changes.", "PC backup", null, "Run now"))
                PcBackup.RunNow(job.Name);
            if (srv == server) LoadBackups();
        }

        /// <summary>Pick a kept version and restore all of it, or a folder from it, to a folder on this PC.</summary>
        async void ShowPcRestore(PcJob j)
        {
            var win = ToolWindow("Restore - PC backup " + j.Name, 900, 640);
            var dock = new DockPanel { Margin = new Thickness(14) };
            var status = Text("Reading the kept versions from the server ...", 14, Theme.Text, FontWeights.SemiBold);
            status.Margin = new Thickness(0, 0, 0, 10);
            status.TextWrapping = TextWrapping.Wrap;
            DockPanel.SetDock(status, Dock.Top);
            dock.Children.Add(status);
            var form = new StackPanel();
            DockPanel.SetDock(form, Dock.Bottom);
            dock.Children.Add(form);
            var list = new ListBox { Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge, FontFamily = new FontFamily("Consolas"), FontSize = 13 };
            dock.Children.Add(list);
            win.Content = dock;
            win.Show();

            var only = new TextBox { Text = "" };
            var target = new TextBox { Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Restored", DateTime.Now.ToString("yyyy-MM-dd HHmm")) };
            form.Children.Add(FormRow("Only this path", only, "Leave empty for everything, or e.g. C:\\Users\\you\\Documents\\Taxes"));
            form.Children.Add(FormRow("Restore into", target, "A new folder is safest; existing files there are overwritten"));
            var go = SmallButton("Restore selected version");
            go.Tag = "on";
            go.HorizontalAlignment = HorizontalAlignment.Left;
            go.IsEnabled = false;
            form.Children.Add(go);
            var log = new TextBox
            {
                IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12, Height = 120, Margin = new Thickness(0, 10, 0, 0),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge,
                Visibility = Visibility.Collapsed,
            };
            form.Children.Add(log);

            var ids = new List<string>();
            var text = new System.Text.StringBuilder();
            int code = await Task.Run(() => PcBackup.RunRestic(j, "snapshots --json --tag serverperf", l => text.Append(l)));
            if (code != 0) { status.Text = "Couldn't read the versions (restic exit " + code + "). Is the server reachable?"; return; }
            foreach (Match m in Regex.Matches(text.ToString(), "\\{[^{}]*?\"time\":\"([^\"]+)\"[^{}]*?\"hostname\":\"([^\"]*)\"[^{}]*?\"short_id\":\"([0-9a-f]+)\""))
            {
                DateTime t;
                string when = DateTime.TryParse(m.Groups[1].Value, out t) ? t.ToString(Fmt.Tf("ddd d MMM yyyy  HH:mm")) : m.Groups[1].Value;
                ids.Add(m.Groups[3].Value);
                list.Items.Add(when + "   " + m.Groups[2].Value + "   " + m.Groups[3].Value);
            }
            if (ids.Count == 0)
            {
                // Field order differs between restic versions: fall back to ids only.
                foreach (Match m in Regex.Matches(text.ToString(), "\"short_id\":\"([0-9a-f]+)\"")) { ids.Add(m.Groups[1].Value); list.Items.Add(m.Groups[1].Value); }
            }
            status.Text = ids.Count == 0 ? "No versions yet." : ids.Count + " versions kept. Newest at the bottom: pick one.";
            if (ids.Count > 0) list.SelectedIndex = ids.Count - 1;
            go.IsEnabled = ids.Count > 0;
            go.Click += async (s, e) =>
            {
                if (list.SelectedIndex < 0) return;
                string id = ids[list.SelectedIndex], dir = target.Text.Trim(), inc = only.Text.Trim();
                if (dir.Length < 3) return;
                if (!Confirm("Restore version " + id + (inc.Length > 0 ? " (only " + inc + ")" : "") + " into\n" + dir + "?\n\nFiles already there with the same names are overwritten.", "Restore", win, "Restore"))
                    return;
                go.IsEnabled = false;
                log.Visibility = Visibility.Visible;
                log.Clear();
                string args = "restore " + id + " --target " + PcBackup.Quote(dir) + (inc.Length > 0 ? " --include " + PcBackup.Quote(inc) : "");
                int rc = await Task.Run(() => PcBackup.RunRestic(j, args, l => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!l.StartsWith("{")) { log.AppendText(l + Environment.NewLine); log.ScrollToEnd(); }
                }))));
                status.Text = rc == 0 ? "Restored into " + dir : "Restore failed (restic exit " + rc + ")";
                status.Foreground = Theme.B(rc == 0 ? Theme.Green : Theme.Red);
                go.IsEnabled = true;
                if (rc == 0) try { System.Diagnostics.Process.Start("explorer.exe", PcBackup.Quote(dir)); } catch (Exception) { }
            };
        }

        static string PcCardKey(PcJob j) { return "pc|" + j.Server + "|" + j.Name; }
    }
}
