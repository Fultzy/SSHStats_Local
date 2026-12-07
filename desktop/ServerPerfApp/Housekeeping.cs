using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ServerPerf
{
    /// <summary>Housekeeping: free up space (apt cache, system logs), prune old snapshots, find the biggest folders.</summary>
    partial class MainWindow
    {
        Window houseWindow;

        static TextBlock Section(string s, double top = 22)
        {
            var t = Text(s, 11, Theme.Dim, FontWeights.SemiBold);
            t.Margin = new Thickness(0, top, 0, 8);
            return t;
        }

        static TextBlock Note(string s = "")
        {
            var t = Text(s, 13, Theme.Dim);
            t.TextWrapping = TextWrapping.Wrap;
            t.Margin = new Thickness(0, 6, 0, 0);
            return t;
        }

        static void SetNote(TextBlock t, Dictionary<string, object> r)
        {
            t.Text = Json.Str(r, "message") ?? "no answer";
            t.Foreground = Theme.B(IsOk(r) ? Theme.Green : Theme.Red);
        }

        void ShowHousekeeping()
        {
            if (houseWindow != null) { houseWindow.Activate(); return; }
            string srv = server;
            var win = ToolWindow("Housekeeping - " + srv, 860, 780);
            houseWindow = win;
            win.Closed += (s, e) => houseWindow = null;
            var sp = new StackPanel { Margin = new Thickness(18, 0, 18, 18) };
            win.Content = new ScrollViewer { Content = sp, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            // ---------------- Free up space
            sp.Children.Add(Section("FREE UP SPACE", 18));
            var apt = SmallButton("Clean", "apt-get autoremove --purge, then apt-get clean");
            var aptNote = Note();
            var row = new DockPanel();
            DockPanel.SetDock(apt, Dock.Right);
            row.Children.Add(apt);
            row.Children.Add(Text("Clear the package cache and remove packages nothing needs any more (old kernels too)", 13, Theme.Title));
            ((TextBlock)row.Children[1]).TextWrapping = TextWrapping.Wrap;
            sp.Children.Add(row);
            sp.Children.Add(aptNote);
            apt.Click += async (s, e) =>
            {
                if (!Confirm("Clean up packages on " + srv + "?\n\nThis removes downloaded package files and packages that were only "
                    + "installed as dependencies and aren't needed now, including old kernels (the running one is kept).", "Clean packages", win)) return;
                apt.IsEnabled = false;
                aptNote.Foreground = Theme.Dim;
                aptNote.Text = "Cleaning ...";
                SetNote(aptNote, await Admin(srv, "apt-clean"));
                apt.IsEnabled = true;
            };

            var jrow = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
            var jsize = new ComboBox { Width = 80, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            foreach (var z in new[] { "100M", "200M", "500M", "1G", "2G" }) jsize.Items.Add(z);
            jsize.SelectedItem = "500M";
            var trim = SmallButton("Trim", "journalctl --vacuum-size");
            var jright = new StackPanel { Orientation = Orientation.Horizontal };
            jright.Children.Add(jsize);
            jright.Children.Add(trim);
            DockPanel.SetDock(jright, Dock.Right);
            jrow.Children.Add(jright);
            var jt = Text("Trim the system logs (journal) down to this size, oldest first", 13, Theme.Title);
            jt.TextWrapping = TextWrapping.Wrap;
            jt.VerticalAlignment = VerticalAlignment.Center;
            jrow.Children.Add(jt);
            sp.Children.Add(jrow);
            var jNote = Note();
            sp.Children.Add(jNote);
            trim.Click += async (s, e) =>
            {
                string z = jsize.SelectedItem as string ?? "500M";
                if (!Confirm("Delete the oldest system logs on " + srv + " until they use " + z + "?\n\nYou can't read the deleted logs afterwards.", "Trim logs", win)) return;
                trim.IsEnabled = false;
                jNote.Foreground = Theme.Dim;
                jNote.Text = "Trimming ...";
                SetNote(jNote, await Admin(srv, "journal-vacuum " + z));
                trim.IsEnabled = true;
            };

            // ---------------- Snapshots
            sp.Children.Add(Section("SNAPSHOTS"));
            var snapList = new StackPanel();
            sp.Children.Add(snapList);
            var snapBar = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            var selOld = SmallButton("Select older than 30 days");
            var delSel = SmallButton("Delete selected");
            delSel.Tag = "danger";
            snapBar.Children.Add(selOld);
            snapBar.Children.Add(delSel);
            sp.Children.Add(snapBar);
            var snapNote = Note();
            sp.Children.Add(snapNote);
            var checks = new List<Tuple<CheckBox, string, string, DateTime?>>();   // box, instance, snapshot, created
            Action drawSnaps = () =>
            {
                snapList.Children.Clear();
                checks.Clear();
                var insts = Json.Arr(lastSample, "instances").Where(x => (Json.Str(x, "source") ?? "incus") == "incus").ToList();
                foreach (var i in insts.OrderBy(x => Json.Str(x, "name")))
                {
                    string name = Json.Str(i, "name");
                    var snaps = Json.Arr(i, "snapshots");
                    if (snaps.Length == 0 || name == null) continue;
                    var h = Text(name + "  (" + snaps.Length + ")", 13, Theme.Title, FontWeights.SemiBold);
                    h.Margin = new Thickness(0, 6, 0, 2);
                    snapList.Children.Add(h);
                    foreach (var sn in snaps)
                    {
                        string sname = Json.Str(sn, "name");
                        if (sname == null) continue;
                        DateTime created;
                        DateTime? when = DateTime.TryParse(Json.Str(sn, "created") ?? "", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out created)
                            ? created : (DateTime?)null;
                        string age = when == null ? "" : "  -  " + when.Value.ToLocalTime().ToString(Fmt.Tf("yyyy-MM-dd HH:mm")) + ", "
                            + Fmt.Span(Math.Max(0, (DateTime.UtcNow - when.Value).TotalSeconds)) + " ago";
                        var cb = new CheckBox { Content = sname + age, Foreground = Theme.Text, Margin = new Thickness(16, 2, 0, 2) };
                        checks.Add(Tuple.Create(cb, name, sname, when));
                        snapList.Children.Add(cb);
                    }
                }
                bool any = checks.Count > 0;
                if (!any) snapList.Children.Add(Text(lastSample == null ? "Waiting for the first reading ..." : "No snapshots.", 13, Theme.Dim));
                selOld.IsEnabled = delSel.IsEnabled = any;
            };
            selOld.Click += (s, e) =>
            {
                foreach (var c in checks) c.Item1.IsChecked = c.Item4 != null && (DateTime.UtcNow - c.Item4.Value).TotalDays > 30;
            };
            delSel.Click += async (s, e) =>
            {
                var pick = checks.Where(c => c.Item1.IsChecked == true).ToList();
                if (pick.Count == 0) { snapNote.Text = "Tick the snapshots to delete first."; snapNote.Foreground = Theme.Dim; return; }
                if (!Confirm("Delete " + pick.Count + " snapshot" + (pick.Count == 1 ? "" : "s") + " on " + srv + "?\n\n"
                    + string.Join("\n", pick.Take(12).Select(c => c.Item2 + " / " + c.Item3)) + (pick.Count > 12 ? "\n..." : "")
                    + "\n\nDeleted snapshots can't be restored.", "Delete snapshots", win)) return;
                delSel.IsEnabled = selOld.IsEnabled = false;
                int done = 0;
                var fails = new List<string>();
                foreach (var c in pick)
                {
                    snapNote.Foreground = Theme.Dim;
                    snapNote.Text = "Deleting " + c.Item2 + " / " + c.Item3 + " (" + (done + 1) + " of " + pick.Count + ") ...";
                    Dictionary<string, object> r;
                    try
                    {
                        r = Json.Parse(await Ssh.RunJson(srv, string.Format("{0} {1} --instance delete-snapshot {2} --source incus --arg {3}",
                            Config.Python, Config.RemoteScript, c.Item2, c.Item3)));
                    }
                    catch (Exception ex) { r = new Dictionary<string, object> { { "ok", false }, { "message", ex.Message } }; }
                    if (IsOk(r)) { done++; c.Item1.IsEnabled = false; c.Item1.IsChecked = false; c.Item1.Opacity = 0.4; }
                    else fails.Add(c.Item2 + " / " + c.Item3 + ": " + Json.Str(r, "message"));
                }
                snapNote.Text = "Deleted " + done + " of " + pick.Count + "." + (fails.Count > 0 ? "\n" + string.Join("\n", fails) : "");
                snapNote.Foreground = Theme.B(fails.Count == 0 ? Theme.Green : Theme.Red);
                delSel.IsEnabled = selOld.IsEnabled = true;
            };
            drawSnaps();

            // ---------------- Biggest folders
            sp.Children.Add(Section("BIGGEST FOLDERS"));
            var duBar = new DockPanel();
            var path = new TextBox { Text = "/", ToolTip = "A folder on the server. Stays on that disk (doesn't cross into other mounts)." };
            var up = SmallButton("Up");
            var scan = SmallButton("Scan");
            var duBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0) };
            duBtns.Children.Add(up);
            duBtns.Children.Add(scan);
            DockPanel.SetDock(duBtns, Dock.Right);
            duBar.Children.Add(duBtns);
            duBar.Children.Add(path);
            sp.Children.Add(duBar);
            var duNote = Note("Scan shows the 30 biggest folders directly inside it. Click one to look inside. Big disks can take a minute.");
            sp.Children.Add(duNote);
            var duList = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            sp.Children.Add(duList);
            Func<string, Task> runScan = null;
            runScan = async p =>
            {
                p = (p ?? "").Trim();
                if (p.Length == 0 || p[0] != '/' || p.Contains("'") || p.Contains("\"") || p.Contains("..")) { duNote.Text = "Enter a full path like /var"; duNote.Foreground = Theme.B(Theme.Red); return; }
                path.Text = p;
                scan.IsEnabled = up.IsEnabled = false;
                duNote.Foreground = Theme.Dim;
                duNote.Text = "Measuring " + p + " ...";
                duList.Children.Clear();
                var r = await Admin(srv, "du '" + p + "'");
                scan.IsEnabled = up.IsEnabled = true;
                if (!IsOk(r)) { SetNote(duNote, r); return; }
                var rows = Json.Arr(r, "rows");
                double total = Json.Num(r, "total") ?? rows.Sum(x => Json.Num(x, "bytes") ?? 0);
                duNote.Text = Json.Str(r, "path") + " uses " + Fmt.Bytes(total) + " in all" + (rows.Length > 0 ? "" : " (no folders inside)") + ".";
                double max = rows.Length > 0 ? (Json.Num(rows[0], "bytes") ?? 1) : 1;
                foreach (var x in rows)
                {
                    string fp = Json.Str(x, "path");
                    double b = Json.Num(x, "bytes") ?? 0;
                    var g = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                    g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
                    g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
                    g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var sz = Text(Fmt.Bytes(b), 13, Theme.Text, FontWeights.SemiBold);
                    sz.VerticalAlignment = VerticalAlignment.Center;
                    var track = new Grid { Height = 8, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
                    track.Children.Add(new Rectangle { Fill = Theme.ChartBack, RadiusX = 3, RadiusY = 3 });
                    track.Children.Add(new Rectangle { Fill = Theme.B(Theme.Accent), RadiusX = 3, RadiusY = 3, HorizontalAlignment = HorizontalAlignment.Left,
                        Width = Math.Max(2, 148 * b / Math.Max(1, max)) });
                    var link = new Button { Content = fp, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(6, 2, 6, 2),
                        ToolTip = "Look inside " + fp, BorderThickness = new Thickness(0), Background = Brushes.Transparent };
                    link.Click += async (s, e) => await runScan(fp);
                    Grid.SetColumn(track, 1);
                    Grid.SetColumn(link, 2);
                    g.Children.Add(sz);
                    g.Children.Add(track);
                    g.Children.Add(link);
                    duList.Children.Add(g);
                }
            };
            scan.Click += async (s, e) => await runScan(path.Text);
            up.Click += async (s, e) =>
            {
                string p = path.Text.Trim().TrimEnd('/');
                int k = p.LastIndexOf('/');
                await runScan(k <= 0 ? "/" : p.Substring(0, k));
            };
            path.KeyDown += async (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) await runScan(path.Text); };
            win.Show();
        }
    }
}
