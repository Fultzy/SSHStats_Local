using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>The More menu on an instance: force stop, rename, change CPU / memory / disk, delete.</summary>
    partial class MainWindow
    {
        /// <summary>
        /// An instance card's ••• menu: first the card's actions that aren't buttons (or didn't fit),
        /// then force stop, rename, size, roll back, automatic snapshots and delete.
        /// </summary>
        ContextMenu InstanceMenu(object i, List<InstAction> first)
        {
            string name = Json.Str(i, "name"), source = Json.Str(i, "source") ?? "incus";
            bool running = Json.Str(i, "status") == "running";
            var menu = new ContextMenu
            {
                Background = Theme.B(Color.FromRgb(0x26, 0x2a, 0x31)), Foreground = Theme.Text, BorderBrush = Theme.CardEdge,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            };
            Action<string, bool, string, Action> item = (label, enabled, tip, act) =>
            {
                var mi = new MenuItem { Header = label, Foreground = Theme.Text, IsEnabled = enabled, ToolTip = tip };
                ToolTipService.SetShowOnDisabled(mi, true);
                mi.Click += (s2, e2) => act();
                menu.Items.Add(mi);
            };
            foreach (var a in first) item(a.Label, a.Enabled, a.Tip, a.Run);
            if (first.Count > 0) menu.Items.Add(new Separator());
            item("Force stop", running, running ? "Like pulling the plug: for an instance that won't stop" : "It isn't running", () => RunInstanceAction("force-stop", name, source));
            if (source == "incus" || source == "lxd")
            {
                item("Rename...", !running && !name.Contains("/"), running ? "Stop it first" : null, () => RenameInstance(name, source));
                item("CPU, memory and disk...", !name.Contains("/"), null, () => EditLimits(i));
                menu.Items.Add(new Separator());
                var target = RollbackTarget(i);
                item(target == null ? "Roll back to last snapshot" : "Roll back to " + target.Name + " (" +
                    (target.Created == null ? "?" : Fmt.Span(Math.Max(0, (DateTime.UtcNow - target.Created.Value).TotalSeconds)) + " ago") + ")...",
                    target != null, target == null ? "No snapshot yet" : "Undo everything since that snapshot (asks first)", () => QuickRollback(i));
                item("Automatic snapshots...", true, "How often Incus takes a snapshot by itself, and how long it keeps each",
                    () => EditSnapshotSchedule(name, source, Json.Obj(i, "snap_schedule")));
            }
            menu.Items.Add(new Separator());
            item("Delete...", !running, running ? "Stop it first" : "Delete it for good", () => DeleteInstance(name, source, Json.Arr(i, "snapshots").Length));
            return menu;
        }

        /// <summary>Run an instance action that takes an argument, showing progress on the instance's card.</summary>
        async void RunInstanceArg(string action, string name, string source, string arg, string doing)
        {
            string srv = server;
            instNotes[name] = Tuple.Create(doing + " ...", Theme.Yellow, DateTime.MaxValue);
            if (lastSample != null) RenderInstances(lastSample);
            Dictionary<string, object> res;
            try
            {
                res = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --instance {2} {3} --source {4}{5}",
                    Config.Python, Config.RemoteScript, action, name, source, arg == null ? "" : " --arg " + arg)));
            }
            catch (Exception e)
            {
                res = new Dictionary<string, object> { { "ok", false }, { "message", e.Message } };
            }
            bool ok = IsOk(res);
            string msg = Json.Str(res, "message") ?? "no answer";
            if (!ok && (msg.Contains("invalid choice") || msg.Contains("unrecognized arguments")))
                msg = "The server script is too old for this. Update it with the server command.";
            instNotes.Remove(name);
            string key = action == "rename" && ok ? arg : name;
            instNotes[key] = Tuple.Create(msg, ok ? Theme.Green : Theme.Red, DateTime.Now.AddSeconds(ok ? 20 : 90));
            if (!ok) Tell(msg, doing);
            if (lastSample != null && srv == server) RenderInstances(lastSample);
        }

        void DeleteInstance(string name, string source, int snapshots)
        {
            if (!SafeName.IsMatch(name ?? "")) return;
            string typed = DarkWindow.Input(this, "Delete " + name + " for good?\n\nIts disk" + (snapshots > 0 ? " and all " + snapshots + " snapshot" + (snapshots == 1 ? "" : "s") : "")
                + " are erased and can't be brought back.\n\nType the name, " + name + ", to confirm:", "ServerPerf - Delete " + name, "", "Delete");
            if (typed == null) return;
            if (typed.Trim() != name) { Tell("The name didn't match, so nothing was deleted.", "Delete"); return; }
            RunInstanceArg("delete", name, source, null, "Deleting " + name);
        }

        static readonly Regex NewNameRe = new Regex(@"^[A-Za-z][A-Za-z0-9-]{0,62}$");

        void RenameInstance(string name, string source)
        {
            string n = DarkWindow.Input(this, "New name for " + name + " (letters, digits and dashes, starting with a letter):", "ServerPerf - Rename", name, "Rename");
            if (n == null || (n = n.Trim()) == name) return;
            if (!NewNameRe.IsMatch(n)) { Tell("That name won't work: use letters, digits and dashes, starting with a letter.", "Rename"); return; }
            if (Json.Arr(lastSample, "instances").Any(x => Json.Str(x, "name") == n)) { Tell(n + " already exists.", "Rename"); return; }
            RunInstanceArg("rename", name, source, n, "Renaming " + name + " to " + n);
        }

        static string GiB(string v)
        {
            // "8GiB" / "8GB" / "8192MiB" -> "8"; "" -> "0"
            if (string.IsNullOrEmpty(v)) return "0";
            var m = Regex.Match(v.Trim(), @"^(\d+(?:\.\d+)?)\s*([KMGT]i?B)?$", RegexOptions.IgnoreCase);
            if (!m.Success) return v;
            double n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            string u = m.Groups[2].Value.ToUpperInvariant();
            double f = u.StartsWith("K") ? 1.0 / (1024 * 1024) : u.StartsWith("M") ? 1.0 / 1024 : u.StartsWith("T") ? 1024 : u.StartsWith("G") ? 1 : 1.0 / (1024.0 * 1024 * 1024);
            return Math.Round(n * f).ToString(CultureInfo.InvariantCulture);
        }

        void EditLimits(object i)
        {
            string name = Json.Str(i, "name");
            var lim = Json.Obj(i, "limits");
            string cpu0 = Json.Str(lim, "cpu") ?? "", mem0 = GiB(Json.Str(lim, "memory")), disk0 = GiB(Json.Str(lim, "disk"));
            if (cpu0 == "") cpu0 = "0";
            var dlg = new DarkWindow("ServerPerf - " + name + " size", false)
            {
                Width = 440, SizeToContent = SizeToContent.Height, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            var sp = new StackPanel { Margin = new Thickness(20, 14, 20, 18) };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var boxes = new List<TextBox>();
            int r = 0;
            foreach (var row in new[] { Tuple.Create("CPU cores", cpu0, "0 = no limit"), Tuple.Create("Memory (GiB)", mem0, "0 = no limit"),
                Tuple.Create("Disk (GiB)", disk0 == "0" ? "" : disk0, "can only grow; empty = leave as is") })
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var t = Text(row.Item1, 13, Theme.Title);
                t.VerticalAlignment = VerticalAlignment.Center;
                var b = new TextBox { Text = row.Item2, Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 10, 4) };
                var hint = Text(row.Item3, 12, Theme.Dim);
                hint.VerticalAlignment = VerticalAlignment.Center;
                var cell = new StackPanel { Orientation = Orientation.Horizontal };
                cell.Children.Add(b);
                cell.Children.Add(hint);
                Grid.SetRow(t, r);
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, 1);
                grid.Children.Add(t);
                grid.Children.Add(cell);
                boxes.Add(b);
                r++;
            }
            sp.Children.Add(grid);
            var note = Text("Containers change right away. A running VM picks up memory and disk changes after a restart.", 12.5, Theme.Dim);
            note.TextWrapping = TextWrapping.Wrap;
            note.Margin = new Thickness(0, 10, 0, 0);
            sp.Children.Add(note);
            var err = Text("", 12.5, Theme.B(Theme.Red));
            err.TextWrapping = TextWrapping.Wrap;
            sp.Children.Add(err);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var save = new Button { Content = "Save", MinWidth = 86, IsDefault = true, Tag = "on", Padding = new Thickness(12, 4, 12, 5) };
            var cancel = new Button { Content = "Cancel", MinWidth = 86, IsCancel = true, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(12, 4, 12, 5) };
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            sp.Children.Add(buttons);
            dlg.Content = sp;
            string arg = null;
            cancel.Click += (s, e) => dlg.Close();
            save.Click += (s, e) =>
            {
                int c, m, d = 0;
                string ds = boxes[2].Text.Trim();
                if (!int.TryParse(boxes[0].Text.Trim(), out c) || !int.TryParse(boxes[1].Text.Trim(), out m) || c < 0 || c > 256 || m < 0 || m > 4096
                    || (ds.Length > 0 && (!int.TryParse(ds, out d) || d < 1)))
                { err.Text = "Use whole numbers."; return; }
                int d0;
                if (d > 0 && int.TryParse(disk0, out d0) && d0 > 0 && d < d0) { err.Text = "Disks can only grow (now " + d0 + " GiB)."; return; }
                var parts = new List<string>();
                if (boxes[0].Text.Trim() != cpu0) parts.Add("cpu=" + c);
                if (boxes[1].Text.Trim() != mem0) parts.Add("memory=" + m);
                if (d > 0 && ds != disk0) parts.Add("disk=" + d);
                if (parts.Count == 0) { dlg.Close(); return; }
                arg = string.Join(",", parts);
                dlg.Close();
            };
            dlg.ShowDialog();
            if (arg != null) RunInstanceArg("set-limits", name, Json.Str(i, "source") ?? "incus", arg, "Changing " + name);
        }
    }
}
