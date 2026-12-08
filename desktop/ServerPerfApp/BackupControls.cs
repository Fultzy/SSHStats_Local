using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>Backup controls: pause/resume, stop, change schedule, new rsync job, remove job,
    /// and the automatic snapshot settings of Incus/LXD instances.</summary>
    partial class MainWindow
    {
        static readonly string[] DayNames = { "Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun" };
        static readonly Regex HmRe = new Regex(@"^([01]?\d|2[0-3]):([0-5]\d)$");
        static readonly Regex JobNameRe = new Regex(@"^[a-z0-9][a-z0-9-]{0,39}$");
        static readonly Regex ServerPathRe = new Regex(@"^/[A-Za-z0-9._@+/-]*$");

        /// <summary>A schedule picker. Returns e.g. "daily 03:00", "weekly sun 04:00", "every 6h", "hourly",
        /// "monthly 1 02:00", "weekdays 03:00" or "off"; null if cancelled.
        /// Snapshot schedules (forSnapshots) offer Off but not Weekdays / Monthly.</summary>
        class SchedulePicker
        {
            public readonly StackPanel Panel = new StackPanel();
            readonly ComboBox kind = new ComboBox { Width = 170, Margin = new Thickness(0, 0, 8, 0) };
            readonly ComboBox day = new ComboBox { Width = 90, Margin = new Thickness(0, 0, 8, 0) };
            readonly ComboBox every = new ComboBox { Width = 90, Margin = new Thickness(0, 0, 8, 0) };
            readonly TextBox time = new TextBox { Text = "03:00", Width = 70, VerticalContentAlignment = VerticalAlignment.Center };
            readonly TextBlock at = Text("at", 13, Theme.Dim);
            readonly List<string> kinds;

            public SchedulePicker(bool forSnapshots, string current)
            {
                kinds = forSnapshots ? new List<string> { "Off", "Every hour", "Every few hours", "Every day", "Every week" }
                                     : new List<string> { "Every hour", "Every few hours", "Every day", "Weekdays", "Every week", "Every month" };
                foreach (var k in kinds) kind.Items.Add(k);
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(kind);
                row.Children.Add(every);
                row.Children.Add(day);
                at.VerticalAlignment = VerticalAlignment.Center;
                at.Margin = new Thickness(0, 0, 8, 0);
                row.Children.Add(at);
                row.Children.Add(time);
                Panel.Children.Add(row);
                foreach (var n in new[] { "2", "3", "4", "6", "8", "12" }) every.Items.Add("every " + n + "h");
                every.SelectedIndex = 3;
                kind.SelectionChanged += (s, e) => Sync();
                Load(current ?? "");
                Sync();
            }

            void Load(string cur)
            {
                var w = cur.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                string k = w.Length > 0 ? w[0] : "daily";
                Func<string, int> idx = label => Math.Max(0, kinds.IndexOf(label));
                if (w.Length > 0 && HmRe.IsMatch(w[w.Length - 1])) time.Text = w[w.Length - 1];
                switch (k)
                {
                    case "off": kind.SelectedIndex = idx("Off"); break;
                    case "hourly": kind.SelectedIndex = idx("Every hour"); break;
                    case "every": kind.SelectedIndex = idx("Every few hours"); if (w.Length > 1) every.SelectedItem = "every " + w[1]; break;
                    case "weekdays": kind.SelectedIndex = idx("Weekdays"); break;
                    case "weekly": kind.SelectedIndex = idx("Every week"); break;
                    case "monthly": kind.SelectedIndex = idx("Every month"); break;
                    default: kind.SelectedIndex = idx("Every day"); break;
                }
                if (k == "weekly" && w.Length > 1)
                {
                    int di = Array.FindIndex(DayNames, d => d.ToLowerInvariant() == w[1].Substring(0, Math.Min(3, w[1].Length)));
                    day.SelectedIndex = Math.Max(0, di);
                }
                if (k == "monthly" && w.Length > 1) day.SelectedItem = w[1];
            }

            void Sync()
            {
                string k = kind.SelectedItem as string ?? "";
                every.Visibility = k == "Every few hours" ? Visibility.Visible : Visibility.Collapsed;
                bool timed = k == "Every day" || k == "Weekdays" || k == "Every week" || k == "Every month";
                at.Visibility = time.Visibility = timed ? Visibility.Visible : Visibility.Collapsed;
                day.Visibility = k == "Every week" || k == "Every month" ? Visibility.Visible : Visibility.Collapsed;
                object keep = day.SelectedItem;
                day.Items.Clear();
                if (k == "Every week") foreach (var d in DayNames) day.Items.Add(d);
                if (k == "Every month") for (int i = 1; i <= 28; i++) day.Items.Add(i.ToString());
                day.SelectedItem = keep;
                if (day.SelectedIndex < 0 && day.Items.Count > 0) day.SelectedIndex = 0;
            }

            /// <summary>The chosen schedule as words, or an error message prefixed with "!".</summary>
            public string Value
            {
                get
                {
                    string k = kind.SelectedItem as string ?? "";
                    string t = time.Text.Trim();
                    bool timed = k == "Every day" || k == "Weekdays" || k == "Every week" || k == "Every month";
                    if (timed && !HmRe.IsMatch(t)) return "!Use a time like 03:00 (24-hour).";
                    switch (k)
                    {
                        case "Off": return "off";
                        case "Every hour": return "hourly";
                        case "Every few hours": return "every " + ((every.SelectedItem as string) ?? "every 6h").Substring(6);
                        case "Every day": return "daily " + t;
                        case "Weekdays": return "weekdays " + t;
                        case "Every week": return "weekly " + ((day.SelectedItem as string) ?? "Sun").ToLowerInvariant() + " " + t;
                        case "Every month": return "monthly " + ((day.SelectedItem as string) ?? "1") + " " + t;
                    }
                    return "!Pick how often.";
                }
            }
        }

        /// <summary>A small dark form: content plus Save/Cancel; validate returns an error or null.</summary>
        bool FormDialog(string title, UIElement content, Func<string> validate, Window owner = null, string saveText = "Save", double width = 480)
        {
            var dlg = new DarkWindow("ServerPerf - " + title, false)
            {
                Width = width, SizeToContent = SizeToContent.Height, Owner = owner ?? this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            var sp = new StackPanel { Margin = new Thickness(20, 14, 20, 18) };
            sp.Children.Add(content);
            var err = Text("", 12.5, Theme.B(Theme.Red));
            err.TextWrapping = TextWrapping.Wrap;
            err.Margin = new Thickness(0, 8, 0, 0);
            sp.Children.Add(err);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            var save = new Button { Content = saveText, MinWidth = 86, IsDefault = true, Tag = "on", Padding = new Thickness(12, 4, 12, 5) };
            var cancel = new Button { Content = "Cancel", MinWidth = 86, IsCancel = true, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 4, 12, 5) };
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            sp.Children.Add(buttons);
            dlg.Content = sp;
            bool ok = false;
            cancel.Click += (s, e) => dlg.Close();
            save.Click += (s, e) =>
            {
                string problem = validate();
                if (problem != null) { err.Text = problem; return; }
                ok = true;
                dlg.Close();
            };
            dlg.ShowDialog();
            return ok;
        }

        static UIElement FormRow(string label, UIElement field, string hint = null)
        {
            var g = new Grid { Margin = new Thickness(0, 5, 0, 5) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var l = Text(label, 13, Theme.Title);
            l.VerticalAlignment = VerticalAlignment.Top;
            l.Margin = new Thickness(0, 4, 0, 0);
            g.Children.Add(l);
            var right = new StackPanel();
            right.Children.Add(field);
            if (hint != null)
            {
                var h = Text(hint, 12, Theme.Dim);
                h.TextWrapping = TextWrapping.Wrap;
                h.Margin = new Thickness(0, 4, 0, 0);
                right.Children.Add(h);
            }
            Grid.SetColumn(right, 1);
            g.Children.Add(right);
            return g;
        }

        /// <summary>Run one backup helper action, show the answer, reload the tab.</summary>
        async Task<bool> BackupAdmin(string args, string title)
        {
            string srv = server;
            var r = await Admin(srv, args);
            string m = Json.Str(r, "message") ?? "no answer";
            if (m.Contains("unknown action")) m = "The server helper is too old for this. Update it in PowerShell with:\n\n" + string.Format(ServerUpdateCmd, srv);
            if (!IsOk(r)) Tell(m, title);
            if (srv == server) { await Task.Delay(800); LoadBackups(); }
            return IsOk(r);
        }

        static string TimerWords(object job)
        {
            // Best guess of the current schedule in picker words, from the OnCalendar value.
            var cal = Json.Arr(job, "calendar").Select(x => x as string).FirstOrDefault() ?? "";
            var m = Regex.Match(cal, @"^(?:(\w{3})(?:\.\.(\w{3}))?\s+)?\*-\*-(\*|\d{1,2})\s+(\d{1,2}):(\d{2})");
            if (cal == "hourly") return "hourly";
            var ev = Regex.Match(cal, @"^\*-\*-\*\s+0?0/(\d+):");
            if (ev.Success) return "every " + ev.Groups[1].Value + "h";
            if (!m.Success) return "daily 03:00";
            string t = int.Parse(m.Groups[4].Value).ToString("00") + ":" + m.Groups[5].Value;
            if (m.Groups[1].Success && m.Groups[2].Success) return "weekdays " + t;
            if (m.Groups[1].Success) return "weekly " + m.Groups[1].Value.ToLowerInvariant() + " " + t;
            if (m.Groups[3].Value != "*") return "monthly " + int.Parse(m.Groups[3].Value) + " " + t;
            return "daily " + t;
        }

        /// <summary>Buttons for a timer job: Stop, Pause/Resume, Change schedule, Remove (app-made jobs).</summary>
        void AddBackupControls(WrapPanel buttons, object j)
        {
            string unit = Json.Str(j, "unit"), timer = Json.Str(j, "timer"), name = Json.Str(j, "name") ?? unit;
            bool running = Json.Str(j, "result") == "running";
            bool paused = Flag(j, "paused");
            if (running)
            {
                var stop = SmallButton("Stop", "Stop the backup that is running now");
                stop.Tag = "danger";
                stop.Click += async (s, e) =>
                {
                    if (Confirm("Stop " + name + " now?\n\nThe copy it was making is left half done until the next run.", "Stop backup", null, "Stop"))
                        await BackupAdmin("backup-stop " + unit, "Stop backup");
                };
                buttons.Children.Add(stop);
            }
            if (!string.IsNullOrEmpty(timer) && Orders.ItemFor(currentOrder, "server", unit) == null)
            {
                var pause = SmallButton(paused ? "Resume schedule" : "Pause schedule",
                    paused ? "Turn the schedule back on" : "Stop it running on schedule until you resume it");
                pause.Click += async (s, e) =>
                {
                    if (paused || Confirm("Pause " + name + "?\n\nIt won't run on its schedule until you resume it. Run now still works.", "Pause backup", null, "Pause"))
                        await BackupAdmin("backup-timer " + timer + (paused ? " on" : " off"), "Pause backup");
                };
                buttons.Children.Add(pause);
                var sched = SmallButton("Change schedule...", "Pick when it runs");
                sched.Click += async (s, e) =>
                {
                    var picker = new SchedulePicker(false, TimerWords(j));
                    var box = new StackPanel();
                    box.Children.Add(FormRow("Runs", picker.Panel, "Times are the server's clock. To go back to the original schedule later, delete /etc/systemd/system/"
                        + timer + ".d/serverperf-schedule.conf on the server."));
                    string words = null;
                    if (FormDialog("Schedule for " + name, box, () => { var v = picker.Value; if (v.StartsWith("!")) return v.Substring(1); words = v; return null; }))
                        await BackupAdmin("backup-schedule " + timer + " " + words, "Change schedule");
                };
                buttons.Children.Add(sched);
            }
            if (Flag(j, "app_made"))
            {
                string job = unit.Replace("serverperf-backup-", "").Replace(".service", "");
                var rm = SmallButton("Remove job", "Delete this job (the backed-up files stay)");
                rm.Tag = "danger";
                rm.Click += async (s, e) =>
                {
                    if (Confirm("Remove the backup job " + job + "?\n\nIt stops running. The files it already backed up are left where they are.", "Remove job", null, "Remove"))
                        await BackupAdmin("backup-remove " + job, "Remove job");
                };
                buttons.Children.Add(rm);
            }
        }

        /// <summary>New rsync backup job, run by a systemd timer that the helper writes.</summary>
        void NewBackupJob(List<string> knownTargets)
        {
            int what = DarkWindow.Ask(this, "What do you want to back up?\n\n"
                + "Folders on the server: copied to another folder on the server (rsync), run by the server.\n\n"
                + "Folders on this PC (" + Environment.MachineName + "): sent to the server over your SSH key, encrypted and versioned (restic), run by Windows.",
                "ServerPerf - New backup job", "Folders on this PC", "Folders on the server", "Cancel");
            if (what == 0) { EditPcBackup(null); return; }
            if (what != 1) return;
            var name = new TextBox { Text = "", Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
            var src = new TextBox { Text = "/srv", HorizontalAlignment = HorizontalAlignment.Stretch };
            string baseDest = knownTargets.FirstOrDefault() ?? "/mnt/backups";
            var dest = new TextBox { Text = baseDest.TrimEnd('/') + "/", HorizontalAlignment = HorizontalAlignment.Stretch };
            name.TextChanged += (s, e) =>
            {
                if (dest.Text.StartsWith(baseDest.TrimEnd('/') + "/")) dest.Text = baseDest.TrimEnd('/') + "/" + name.Text.Trim();
            };
            var mirror = new RadioButton { Content = "Mirror: the copy matches the source, files deleted there are deleted in the copy", IsChecked = true, Margin = new Thickness(0, 2, 0, 4) };
            var keep = new RadioButton { Content = "Keep: never delete from the copy, only add and update", Margin = new Thickness(0, 2, 0, 0) };
            var modes = new StackPanel();
            modes.Children.Add(mirror);
            modes.Children.Add(keep);
            var picker = new SchedulePicker(false, "daily 03:00");
            var box = new StackPanel();
            var intro = Text("Copies a folder on the server to another folder (another disk is best) with rsync, on a schedule. "
                + "It runs as root at low priority, and shows up on this tab like any other job.", 12.5, Theme.Dim);
            intro.TextWrapping = TextWrapping.Wrap;
            intro.Margin = new Thickness(0, 0, 0, 8);
            box.Children.Add(intro);
            box.Children.Add(FormRow("Name", name, "Lowercase letters, digits and dashes, e.g. game-servers"));
            box.Children.Add(FormRow("Back up", src, "A folder on the server"));
            box.Children.Add(FormRow("Copy to", dest, "Created if it doesn't exist"));
            box.Children.Add(FormRow("Mode", modes));
            box.Children.Add(FormRow("Runs", picker.Panel));
            string args = null;
            bool ok = FormDialog("New backup job", box, () =>
            {
                string n = name.Text.Trim(), sp = src.Text.Trim().TrimEnd('/'), dp = dest.Text.Trim().TrimEnd('/');
                if (!JobNameRe.IsMatch(n)) return "Name: lowercase letters, digits and dashes.";
                if (!ServerPathRe.IsMatch(sp) || sp.Length < 2) return "Back up: a full path like /srv/games (letters, digits, . _ - only).";
                if (!ServerPathRe.IsMatch(dp) || dp.Length < 2) return "Copy to: a full path like /mnt/backups/games (letters, digits, . _ - only).";
                if (dp == sp || dp.StartsWith(sp + "/") || sp.StartsWith(dp + "/")) return "The two folders can't be inside each other.";
                var v = picker.Value;
                if (v.StartsWith("!")) return v.Substring(1);
                args = "backup-create " + n + " " + sp + " " + dp + " " + ((mirror.IsChecked ?? false) ? "mirror" : "keep") + " " + v;
                return null;
            }, null, "Create", 620);
            if (ok && args != null) { var _ = BackupAdmin(args, "New backup job"); }
        }

        /// <summary>Automatic snapshot settings for one instance (Incus / LXD).</summary>
        void EditSnapshotSchedule(string inst, string src, object current, IEnumerable<string> choices = null, Window owner = null)
        {
            ComboBox pick = null;
            if (choices != null)
            {
                pick = new ComboBox { Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
                foreach (var c in choices) pick.Items.Add(c);
                if (pick.Items.Count == 0) { Tell("Every Incus/LXD instance already has automatic snapshots.", "Automatic snapshots"); return; }
                pick.SelectedIndex = 0;
            }
            string raw = Json.Str(current, "schedule_raw") ?? "";
            string words = "daily 02:00";
            var cm = Regex.Match(raw, @"^(\d{1,2}) (\*|\*/\d+|\d{1,2}) \* \* (\*|\d)$");
            if (cm.Success)
            {
                string h = cm.Groups[2].Value, t = (h.StartsWith("*") ? "00" : int.Parse(h).ToString("00")) + ":" + int.Parse(cm.Groups[1].Value).ToString("00");
                if (h == "*") words = "hourly";
                else if (h.StartsWith("*/")) words = "every " + h.Substring(2) + "h";
                else if (cm.Groups[3].Value != "*") words = "weekly " + DayNames[(int.Parse(cm.Groups[3].Value) + 6) % 7].ToLowerInvariant() + " " + t;
                else words = "daily " + t;
            }
            var picker = new SchedulePicker(true, current == null ? "daily 02:00" : words);
            var keepBox = new ComboBox { Width = 140, HorizontalAlignment = HorizontalAlignment.Left };
            var keeps = new[] { "1d", "2d", "3d", "7d", "14d", "30d", "60d", "90d", "365d", "never" };
            foreach (var k in keeps) keepBox.Items.Add(k == "never" ? "forever" : k.Replace("d", " days").Replace("1 days", "1 day"));
            string exp = Json.Str(current, "expiry") ?? "7d";
            int ki = Array.IndexOf(keeps, string.IsNullOrEmpty(exp) ? (current == null ? "7d" : "never") : exp);
            keepBox.SelectedIndex = ki >= 0 ? ki : 3;
            var stopped = new CheckBox { Content = "Also while the instance is stopped", IsChecked = Flag(current, "snapshots_when_stopped") };
            var box = new StackPanel();
            if (pick != null) box.Children.Add(FormRow("Instance", pick));
            box.Children.Add(FormRow("Take one", picker.Panel, "Server's clock. Off removes the schedule; existing snapshots stay."));
            box.Children.Add(FormRow("Keep each for", keepBox, "Older automatic snapshots are deleted by Incus/LXD. Snapshots you take by hand are kept."));
            box.Children.Add(FormRow("", stopped, "A stopped instance doesn't change, so this is usually left off."));
            string arg = null, target = inst;
            bool ok = FormDialog("Automatic snapshots" + (inst != null ? " - " + inst : ""), box, () =>
            {
                var v = picker.Value;
                if (v.StartsWith("!")) return v.Substring(1);
                var w = v.Split(' ');
                string sched = w[0] == "off" ? "off" : w[0] == "hourly" ? "hourly" : w[0] == "every" ? "every-" + w[1]
                    : w[0] == "weekly" ? "weekly-" + w[1] + "-" + w[2] : "daily-" + w[1];
                arg = "schedule=" + sched + ",keep=" + keeps[Math.Max(0, keepBox.SelectedIndex)] + ",stopped=" + ((stopped.IsChecked ?? false) ? "1" : "0");
                if (pick != null) target = pick.SelectedItem as string;
                return target == null ? "Pick an instance." : null;
            }, owner, "Save", 560);
            if (!ok || arg == null) return;
            string source = src;
            if (pick != null)
            {
                var hit = Json.Arr(lastSample, "instances").FirstOrDefault(x => Json.Str(x, "name") == target);
                source = Json.Str(hit, "source") ?? "incus";
            }
            SaveSnapshotSchedule(target, source, arg, owner);
        }

        async void SaveSnapshotSchedule(string inst, string source, string arg, Window owner = null)
        {
            string srv = server;
            var r = await InstanceCall(srv, "snap-schedule", inst, arg, source);
            if (!IsOk(r)) Tell(SnapMessage(r), "Automatic snapshots", owner);
            if (srv == server) LoadBackups();
        }
    }
}
