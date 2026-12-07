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
            if (m.Contains("invalid choice") || m.Contains("unrecognized arguments"))
                return "The server script is too old for this. Update it with the server command.";
            if (m.Contains("subsequent snapshot") || m.Contains("remove_snapshots"))
                return m + "\n\nThis instance's storage is ZFS, which can only go back to the newest snapshot. To restore an older one, "
                    + "delete the snapshots taken after it first (note: that includes any \"before-restore\" snapshot).";
            return m;
        }

        void ShowSnapshots(string name, string source = "incus")
        {
            if (!SafeName.IsMatch(name ?? "")) return;
            Window existing;
            if (snapWindows.TryGetValue(name, out existing)) { existing.Activate(); return; }
            string srv = server;
            var win = ToolWindow("Snapshots - " + name + " on " + srv, 760, 560);
            snapWindows[name] = win;
            bool busy = false;

            var dock = new DockPanel { Margin = new Thickness(18) };
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var take = SmallButton("Take snapshot now");
            take.Tag = "on";
            DockPanel.SetDock(take, Dock.Right);
            bar.Children.Add(take);
            var head = Text(name, 15, Theme.Text, FontWeights.SemiBold);
            head.VerticalAlignment = VerticalAlignment.Center;
            bar.Children.Add(head);
            DockPanel.SetDock(bar, Dock.Top);
            dock.Children.Add(bar);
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
                var snaps = Json.Arr(inst, "snapshots")
                    .Select(sn =>
                    {
                        DateTime t;
                        bool has = DateTime.TryParse(Json.Str(sn, "created") ?? "", CultureInfo.InvariantCulture,
                            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t);
                        return Tuple.Create(Json.Str(sn, "name"), has ? t : (DateTime?)null);
                    })
                    .Where(x => x.Item1 != null)
                    .OrderByDescending(x => x.Item2 ?? DateTime.MinValue).ToList();
                string sig = (busy ? "busy|" : "") + string.Join("|", snaps.Select(x => x.Item1));
                take.IsEnabled = !busy;
                if (sig == drawn) return;
                drawn = sig;
                list.Children.Clear();
                if (inst == null) { list.Children.Add(Text("Waiting for a reading of " + name + " ...", 13, Theme.Dim)); return; }
                if (snaps.Count == 0) list.Children.Add(Text("No snapshots yet. Take one before you change something risky.", 13, Theme.Dim));
                foreach (var x in snaps)
                {
                    string snap = x.Item1;
                    var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var n = Text(snap, 13.5, Theme.Title, FontWeights.SemiBold);
                    n.VerticalAlignment = VerticalAlignment.Center;
                    n.TextTrimming = TextTrimming.CharacterEllipsis;
                    var when = Text(x.Item2 == null ? "" : x.Item2.Value.ToLocalTime().ToString(Fmt.Tf("yyyy-MM-dd HH:mm")) + "  (" +
                        Fmt.Span(Math.Max(0, (DateTime.UtcNow - x.Item2.Value).TotalSeconds)) + " ago)", 13, Theme.Dim);
                    when.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(when, 1);
                    var btns = new StackPanel { Orientation = Orientation.Horizontal };
                    Grid.SetColumn(btns, 2);
                    var restore = SmallButton("Restore", "Put " + name + " back to how it was at " + snap);
                    var del = SmallButton("Delete");
                    del.Tag = "danger";
                    restore.IsEnabled = del.IsEnabled = !busy;
                    btns.Children.Add(restore);
                    btns.Children.Add(del);
                    row.Children.Add(n);
                    row.Children.Add(when);
                    row.Children.Add(btns);
                    list.Children.Add(row);

                    restore.Click += async (s, e) =>
                    {
                        if (!Confirm("Restore " + name + " to snapshot " + snap + "?\n\nEverything that changed in " + name + " since then "
                            + "(files, installed software, settings, data) is thrown away and can't be brought back. "
                            + "If it is running, it restarts.", "Restore snapshot", win)) return;
                        int first = DarkWindow.Ask(win, "Take a snapshot of " + name + " as it is right now first, so you can come back to it?",
                            "ServerPerf - Save current state first?", "Snapshot, then restore", "Restore without saving", "Cancel");
                        if (first != 0 && first != 1) return;
                        if (first == 0)
                        {
                            say("Saving the current state first ...", Theme.Yellow);
                            if (!await act("snapshot", "before-restore-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"))) return;
                        }
                        say("Restoring " + name + " to " + snap + " ... (this can take a few minutes)", Theme.Yellow);
                        await act("restore-snapshot", snap);
                    };
                    del.Click += async (s, e) =>
                    {
                        if (!Confirm("Delete snapshot " + snap + " of " + name + "?\n\nYou can't restore to it afterwards.", "Delete snapshot", win)) return;
                        say("Deleting " + snap + " ...", Theme.Yellow);
                        await act("delete-snapshot", snap);
                    };
                }
            };

            take.Click += async (s, e) =>
            {
                say("Taking a snapshot of " + name + " ...", Theme.Yellow);
                await act("snapshot", null);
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
