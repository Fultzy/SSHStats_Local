using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ServerPerf
{
    /// <summary>The Snapshots window for one Incus instance: take, restore and delete snapshots.</summary>
    partial class MainWindow
    {
        readonly Dictionary<string, Window> snapWindows = new Dictionary<string, Window>();

        async Task<Dictionary<string, object>> InstanceCall(string srv, string action, string name, string arg, string source = "incus")
        {
            try
            {
                return Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --instance {2} {3} --source {5}{4}",
                    Config.Python, Config.RemoteScript, action, name, arg == null ? "" : " --arg " + arg, source == "lxd" ? "lxd" : "incus")));
            }
            catch (Exception e)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", e.Message } };
            }
        }

        static string SnapMessage(Dictionary<string, object> r)
        {
            string m = Json.Str(r, "message") ?? "no answer";
            if (m.Contains("invalid choice") || m.Contains("unrecognized arguments") || m.StartsWith("unknown action"))
                return "The server script is too old for this. Update it with the server command.";
            if (m.Contains("subsequent snapshot") || m.Contains("remove_snapshots"))
                return m + "\n\nThis instance's storage is ZFS, which can only go back to the newest snapshot. To restore an older one, "
                    + "delete the snapshots taken after it first (note: that includes any \"before-restore\" snapshot).";
            return m;
        }

        /// <summary>One snapshot as the server reports it.</summary>
        class Snap
        {
            public string Name;
            public DateTime? Created, Expires;
            public bool Auto;
            public bool BeforeRestore { get { return Name.StartsWith("before-restore-"); } }
            public string Kind { get { return BeforeRestore ? "before restore" : Auto ? "automatic" : "by hand"; } }
        }

        /// <summary>An instance's snapshots, newest first.</summary>
        static List<Snap> SnapsOf(object inst)
        {
            Func<string, DateTime?> utc = v =>
            {
                DateTime t;
                return DateTime.TryParse(v ?? "", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t)
                    ? t : (DateTime?)null;
            };
            return Json.Arr(inst, "snapshots")
                .Where(sn => Json.Str(sn, "name") != null)
                .Select(sn =>
                {
                    double? ex = Json.Num(sn, "expires");
                    return new Snap
                    {
                        Name = Json.Str(sn, "name"), Created = utc(Json.Str(sn, "created")),
                        Expires = ex > 0 ? DateTimeOffset.FromUnixTimeSeconds((long)ex.Value).UtcDateTime : (DateTime?)null,
                        Auto = Json.Get(sn, "auto") is bool && (bool)Json.Get(sn, "auto"),
                    };
                })
                .OrderByDescending(x => x.Created ?? DateTime.MinValue).ToList();
        }

        /// <summary>The snapshot "Roll back" goes to: the newest one that isn't a save made just before an earlier restore.</summary>
        static Snap RollbackTarget(object inst)
        {
            return SnapsOf(inst).FirstOrDefault(x => !x.BeforeRestore);
        }

        static string SnapWhen(Snap x)
        {
            return x.Created == null ? "an unknown time" : x.Created.Value.ToLocalTime().ToString(Fmt.Tf("ddd yyyy-MM-dd HH:mm")) + " ("
                + Fmt.Span(Math.Max(0, (DateTime.UtcNow - x.Created.Value).TotalSeconds)) + " ago)";
        }

        /// <summary>The instance's automatic snapshot schedule in a few words, e.g. "Every day at 02:00, kept 7 days".</summary>
        static string ScheduleWords(object inst)
        {
            var sc = Json.Obj(inst, "snap_schedule");
            if (sc == null) return null;
            string exp = Json.Str(sc, "expiry");
            return (Json.Str(sc, "text") ?? Json.Str(sc, "schedule_raw")) + ", kept " + (string.IsNullOrEmpty(exp) ? "forever" : KeepWords(exp));
        }

        static string KeepWords(string exp)
        {
            var m = System.Text.RegularExpressions.Regex.Match(exp ?? "", @"^(\d+)\s*([HdwMy])$");
            if (!m.Success) return exp;
            int n = int.Parse(m.Groups[1].Value);
            string u = new Dictionary<string, string> { { "H", "hour" }, { "d", "day" }, { "w", "week" }, { "M", "month" }, { "y", "year" } }[m.Groups[2].Value];
            return n + " " + u + (n == 1 ? "" : "s");
        }

        /// <summary>Restore an instance to one of its snapshots, with the confirms that go with it.
        /// act(action, snapshot) runs one --instance call and reports whether it worked; say shows progress.</summary>
        async Task<bool> RestoreFlow(string name, Snap snap, object inst, Window owner,
            Func<string, string, Task<bool>> act, Action<string, Color> say, bool quick = false)
        {
            var all = SnapsOf(inst);
            var newer = all.Where(x => x.Created != null && snap.Created != null && x.Created > snap.Created).ToList();
            bool zfs = Json.Str(inst, "storage_driver") == "zfs";
            if (zfs && newer.Count > 0)
            {
                Tell(name + "'s storage is ZFS, which can only go back to its newest snapshot. " + snap.Name + " has " + newer.Count
                    + " newer snapshot" + (newer.Count == 1 ? "" : "s") + " (" + string.Join(", ", newer.Take(5).Select(x => x.Name)) + (newer.Count > 5 ? ", ..." : "")
                    + ").\n\nDelete those first in the Snapshots window, then restore.", "Can't restore that far back", owner);
                return false;
            }
            bool running = Json.Str(inst, "status") == "running";
            string q = (quick ? "Roll " + name + " back to its last snapshot?\n\n" : "Restore " + name + " to this snapshot?\n\n")
                + snap.Name + ", " + snap.Kind + ", taken " + SnapWhen(snap) + ".\n\n"
                + "Everything that changed in " + name + " since then (files, installed software, settings, data) is thrown away. "
                + (running ? "It restarts as part of this." : "");
            int choice;
            if (zfs)
            {
                // A save-first snapshot would itself be newer than the target, which ZFS then refuses to go past.
                choice = DarkWindow.Ask(owner ?? this, q + "\n\nThis can't be undone: on ZFS storage a save of the current state would block the restore.",
                    "ServerPerf - Roll back " + name, true, "Restore", "Cancel") == 0 ? 1 : -1;
            }
            else
            {
                choice = DarkWindow.Ask(owner ?? this, q + "\n\nSave the current state as a snapshot first, so you can come back to it?",
                    "ServerPerf - Roll back " + name, true, "Save, then restore", "Restore without saving", "Cancel");
            }
            if (choice != 0 && choice != 1) return false;
            if (choice == 0)
            {
                say("Saving " + name + "'s current state first ...", Theme.Yellow);
                if (!await act("snapshot", "before-restore-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"))) return false;
            }
            say("Restoring " + name + " to " + snap.Name + " ... (this can take a few minutes)", Theme.Yellow);
            return await act("restore-snapshot", snap.Name);
        }

        /// <summary>The Roll back item on an instance's More menu: restore its last snapshot, progress on the card.</summary>
        async void QuickRollback(object inst)
        {
            string name = Json.Str(inst, "name"), source = Json.Str(inst, "source") ?? "incus", srv = server;
            var snap = RollbackTarget(inst);
            if (snap == null || !SafeName.IsMatch(name ?? "")) return;
            Action<string, Color> say = (t, c) =>
            {
                instNotes[name] = Tuple.Create(t, c, c == Theme.Yellow ? DateTime.MaxValue : DateTime.Now.AddSeconds(c == Theme.Green ? 20 : 90));
                if (lastSample != null && srv == server) RenderInstances(lastSample);
            };
            Func<string, string, Task<bool>> act = async (action, arg) =>
            {
                var r = await InstanceCall(srv, action, name, arg, source);
                bool ok = IsOk(r);
                if (!ok) { say(SnapMessage(r), Theme.Red); Tell(SnapMessage(r), "Roll back " + name); }
                else if (action == "restore-snapshot") say(Json.Str(r, "message") ?? "restored", Theme.Green);
                return ok;
            };
            await RestoreFlow(name, snap, inst, this, act, say, true);
        }

        static readonly System.Text.RegularExpressions.Regex SnapNameRe =
            new System.Text.RegularExpressions.Regex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,62}$");

        static string CheckSnapName(string n, IEnumerable<Snap> existing, string except = null)
        {
            if (string.IsNullOrEmpty(n)) return "Type a name.";
            if (!SnapNameRe.IsMatch(n)) return "Use letters, digits, dots, dashes and underscores (no spaces), up to 63 characters, starting with a letter or digit.";
            if (n != except && existing.Any(x => x.Name == n)) return "There is already a snapshot called " + n + ".";
            return null;
        }

        /// <summary>Name for a snapshot taken by hand; null if cancelled.</summary>
        string AskSnapName(Window owner, string inst, List<Snap> existing)
        {
            var box = new TextBox { Text = "snap-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"), Width = 320, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(4) };
            var panel = new StackPanel();
            panel.Children.Add(FormRow("Name", box, "For example before-update or clean-install. Spaces become dashes. "
                + "Snapshots you take by hand are kept until you delete them; the automatic schedule never removes them."));
            string result = null;
            box.Loaded += (s, e) => { box.Focus(); box.SelectAll(); };
            bool ok = FormDialog("Take snapshot - " + inst, panel, () =>
            {
                string n = (box.Text ?? "").Trim().Replace(' ', '-');
                string err = CheckSnapName(n, existing);
                if (err == null) result = n;
                return err;
            }, owner, "Take snapshot", 520);
            return ok ? result : null;
        }

        /// <summary>Rename and/or keep one snapshot. Returns the --arg (OLD:NEW or OLD:NEW:keep), or null if cancelled or nothing changes.</summary>
        string AskSnapRename(Window owner, string inst, Snap snap, List<Snap> existing)
        {
            var box = new TextBox { Text = snap.Name, Width = 320, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(4) };
            var panel = new StackPanel();
            panel.Children.Add(FormRow("New name", box, "Letters, digits, dots, dashes and underscores. Spaces become dashes."));
            CheckBox keep = null;
            if (snap.Expires != null)
            {
                keep = new CheckBox { Content = "Keep it until I delete it", IsChecked = true };
                panel.Children.Add(FormRow("", keep, "Incus would otherwise delete it in "
                    + Fmt.Span(Math.Max(0, (snap.Expires.Value - DateTime.UtcNow).TotalSeconds)) + " with the other old automatic snapshots. "
                    + "Renaming alone doesn't change that."));
            }
            else
            {
                var t = Text("This snapshot is already kept until you delete it; renaming doesn't change that.", 12, Theme.Dim);
                t.TextWrapping = TextWrapping.Wrap;
                t.Margin = new Thickness(0, 6, 0, 0);
                panel.Children.Add(t);
            }
            string result = null;
            box.Loaded += (s, e) => { box.Focus(); box.SelectAll(); };
            bool ok = FormDialog("Rename snapshot - " + inst, panel, () =>
            {
                string n = (box.Text ?? "").Trim().Replace(' ', '-');
                string err = CheckSnapName(n, existing, snap.Name);
                if (err != null) return err;
                bool k = keep != null && (keep.IsChecked ?? false);
                if (n == snap.Name && !k) return "Type a new name" + (keep != null ? " or tick Keep." : ".");
                result = snap.Name + ":" + n + (k ? ":keep" : "");
                return null;
            }, owner, "Save", 540);
            return ok ? result : null;
        }

        void ShowSnapshots(string name, string source = "incus")
        {
            if (!SafeName.IsMatch(name ?? "")) return;
            Window existing;
            if (snapWindows.TryGetValue(name, out existing)) { existing.Activate(); return; }
            string srv = server;
            var win = ToolWindow("Snapshots - " + name + " on " + srv, 880, 560);
            snapWindows[name] = win;
            bool busy = false;

            var dock = new DockPanel { Margin = new Thickness(18) };
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var take = SmallButton("Take snapshot now", "Kept until you delete it, even when automatic ones expire");
            take.Tag = "on";
            DockPanel.SetDock(take, Dock.Right);
            bar.Children.Add(take);
            var back = SmallButton("Roll back to last snapshot");
            DockPanel.SetDock(back, Dock.Right);
            bar.Children.Add(back);
            var head = Text(name, 15, Theme.Text, FontWeights.SemiBold);
            head.VerticalAlignment = VerticalAlignment.Center;
            bar.Children.Add(head);
            DockPanel.SetDock(bar, Dock.Top);
            dock.Children.Add(bar);
            // Automatic snapshot schedule, with a button to change it.
            var sched = new DockPanel { Margin = new Thickness(0, 4, 0, 8) };
            var schedBtn = SmallButton("Change schedule...", "How often Incus takes a snapshot by itself, and how long it keeps each");
            DockPanel.SetDock(schedBtn, Dock.Right);
            sched.Children.Add(schedBtn);
            var schedText = Text("", 13, Theme.Text);
            schedText.TextWrapping = TextWrapping.Wrap;
            schedText.VerticalAlignment = VerticalAlignment.Center;
            sched.Children.Add(schedText);
            DockPanel.SetDock(sched, Dock.Top);
            dock.Children.Add(sched);
            var status = Text("Restore puts the instance back exactly as it was when the snapshot was taken.", 13, Theme.Dim);
            status.TextWrapping = TextWrapping.Wrap;
            status.Margin = new Thickness(0, 0, 0, 12);
            DockPanel.SetDock(status, Dock.Top);
            dock.Children.Add(status);
            var list = new StackPanel();
            dock.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            win.Content = dock;

            Action<string, Color> say = (t, c) => { status.Text = t; status.Foreground = Theme.B(c); };
            string drawn = null;
            Action draw = null;
            Func<string, string, Task<bool>> act = async (action, snap) =>
            {
                busy = true;
                draw();
                var r = await InstanceCall(srv, action, name, snap, source);
                busy = false;
                bool ok = IsOk(r);
                say(SnapMessage(r), ok ? Theme.Green : Theme.Red);
                drawn = null;
                draw();
                return ok;
            };

            draw = () =>
            {
                var inst = Json.Arr(lastSample, "instances").FirstOrDefault(x => Json.Str(x, "name") == name);
                var snaps = SnapsOf(inst);
                var target = RollbackTarget(inst);
                var sc = Json.Obj(inst, "snap_schedule");
                string words = ScheduleWords(inst);
                double? next = Json.Num(sc, "next");
                schedText.Text = inst == null ? "" : words == null
                    ? "No automatic snapshots. Set a schedule and Incus takes them by itself, and deletes old ones."
                    : "Automatic: " + words + "." + (next > 0 ? "  Next " + Fmt.Local(next.Value).ToString(Fmt.Tf("ddd HH:mm")) + "." : "")
                      + (Flag(sc, "paused") ? "  Paused while " + name + " is stopped." : "");
                schedText.Foreground = words == null ? Theme.Dim : Theme.Text;
                schedBtn.Content = words == null ? "Set a schedule..." : "Change schedule...";
                schedBtn.IsEnabled = !busy && inst != null;
                back.IsEnabled = !busy && target != null;
                back.ToolTip = target == null ? "No snapshot to go back to yet" : "Put " + name + " back to " + target.Name + ", taken " + SnapWhen(target);
                string sig = (busy ? "busy|" : "") + string.Join("|", snaps.Select(x => x.Name + (x.Expires == null ? "" : "e")));
                take.IsEnabled = !busy;
                if (sig == drawn) return;
                drawn = sig;
                list.Children.Clear();
                if (inst == null) { list.Children.Add(Text("Waiting for a reading of " + name + " ...", 13, Theme.Dim)); return; }
                if (snaps.Count == 0) list.Children.Add(Text("No snapshots yet. Take one before you change something risky.", 13, Theme.Dim));
                foreach (var x in snaps)
                {
                    string snap = x.Name;
                    var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var nameCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                    var n = Text(snap, 13.5, Theme.Title, FontWeights.SemiBold);
                    n.TextTrimming = TextTrimming.CharacterEllipsis;
                    n.ToolTip = snap;
                    nameCol.Children.Add(n);
                    var kind = Text(x.Kind + (x.Expires == null ? ", kept until deleted" : ", deleted by Incus in "
                        + Fmt.Span(Math.Max(0, (x.Expires.Value - DateTime.UtcNow).TotalSeconds))), 11.5, x.Auto ? Theme.B(Theme.Teal) : Theme.Dim);
                    if (x.Expires != null) kind.ToolTip = "Expires " + x.Expires.Value.ToLocalTime().ToString(Fmt.Tf("ddd yyyy-MM-dd HH:mm"));
                    nameCol.Children.Add(kind);
                    var when = Text(x.Created == null ? "" : x.Created.Value.ToLocalTime().ToString(Fmt.Tf("yyyy-MM-dd HH:mm")) + "  (" +
                        Fmt.Span(Math.Max(0, (DateTime.UtcNow - x.Created.Value).TotalSeconds)) + " ago)", 13, Theme.Dim);
                    when.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(when, 1);
                    var btns = new StackPanel { Orientation = Orientation.Horizontal };
                    Grid.SetColumn(btns, 2);
                    var ren = SmallButton(x.Expires == null ? "Rename" : "Rename / keep", x.Expires == null ? "Give " + snap + " a name you'll recognize"
                        : "Give " + snap + " a name, and keep it so Incus doesn't delete it with the old automatic ones");
                    var restore = SmallButton("Restore", "Put " + name + " back to how it was at " + snap);
                    var del = SmallButton("Delete");
                    del.Tag = "danger";
                    ren.IsEnabled = restore.IsEnabled = del.IsEnabled = !busy;
                    btns.Children.Add(ren);
                    btns.Children.Add(restore);
                    btns.Children.Add(del);
                    row.Children.Add(nameCol);
                    row.Children.Add(when);
                    row.Children.Add(btns);
                    list.Children.Add(row);

                    restore.Click += async (s, e) => await RestoreFlow(name, x, inst, win, act, say);
                    ren.Click += async (s, e) =>
                    {
                        string arg = AskSnapRename(win, name, x, snaps);
                        if (arg == null) return;
                        say("Saving " + snap + " ...", Theme.Yellow);
                        await act("rename-snapshot", arg);
                    };
                    del.Click += async (s, e) =>
                    {
                        if (!Confirm("Delete snapshot " + snap + " of " + name + "?\n\nYou can't restore to it afterwards.", "Delete snapshot", win)) return;
                        say("Deleting " + snap + " ...", Theme.Yellow);
                        await act("delete-snapshot", snap);
                    };
                }
            };

            back.Click += async (s, e) =>
            {
                var inst = Json.Arr(lastSample, "instances").FirstOrDefault(x => Json.Str(x, "name") == name);
                var target = RollbackTarget(inst);
                if (target != null) await RestoreFlow(name, target, inst, win, act, say, true);
            };
            schedBtn.Click += (s, e) =>
            {
                var inst = Json.Arr(lastSample, "instances").FirstOrDefault(x => Json.Str(x, "name") == name);
                EditSnapshotSchedule(name, source, Json.Obj(inst, "snap_schedule"), null, win);
            };
            take.Click += async (s, e) =>
            {
                var inst = Json.Arr(lastSample, "instances").FirstOrDefault(x => Json.Str(x, "name") == name);
                string snapName = AskSnapName(win, name, SnapsOf(inst));
                if (snapName == null) return;
                say("Taking snapshot " + snapName + " of " + name + " ...", Theme.Yellow);
                await act("snapshot", snapName);
            };

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (s, e) => draw();
            timer.Start();
            win.Closing += (s, e) =>
            {
                if (busy && !Confirm("A snapshot action is still running on the server; it will finish there. Close anyway?", "Still working", win, "Close"))
                    e.Cancel = true;
            };
            win.Closed += (s, e) => { timer.Stop(); snapWindows.Remove(name); };
            draw();
            win.Show();
        }
    }
}
