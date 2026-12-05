using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>Service controls: start / stop / restart a systemd service and read its recent logs.
    /// Changes go through the root-owned serverperf-admin helper that install.sh sets up with a
    /// sudo rule for that one file; nothing else runs as root.</summary>
    partial class MainWindow
    {
        const string AdminCmd = "sudo -n /usr/local/lib/serverperf/serverperf-admin ";
        static readonly Regex UnitName = new Regex(@"^[A-Za-z0-9][A-Za-z0-9@._:\\-]{0,199}\.(service|timer|socket|mount|path|target)$");
        static readonly HashSet<string> NoStop = new HashSet<string> { "ssh.service", "sshd.service", "ssh.socket", "systemd-journald.service", "dbus.service" };

        // Per-service note shown under a failed service while an action runs or just finished.
        readonly Dictionary<string, Tuple<string, Color, DateTime>> svcNotes = new Dictionary<string, Tuple<string, Color, DateTime>>();

        /// <summary>Run one serverperf-admin action on a server and return its JSON answer.</summary>
        static async Task<Dictionary<string, object>> Admin(string srv, string args)
        {
            try
            {
                return Json.Parse(await Ssh.RunJson(srv, AdminCmd + args));
            }
            catch (Exception e)
            {
                return new Dictionary<string, object> { { "ok", false }, { "message", AdminError(e.Message, srv) } };
            }
        }

        static string AdminError(string m, string srv)
        {
            if (m.Contains("password is required") || m.Contains("not allowed") || m.Contains("command not found") || m.Contains("No such file"))
                return "Server controls aren't set up on " + srv + " yet. Run the server update command; it adds a sudo rule for the ServerPerf helper only.";
            return m;
        }

        static bool IsOk(Dictionary<string, object> r)
        {
            return Json.Get(r, "ok") is bool && (bool)Json.Get(r, "ok");
        }

        /// <summary>A plain dark window owned by the main window, for logs, lists and progress.</summary>
        Window ToolWindow(string title, double w, double h)
        {
            var win = new Window
            {
                Title = title, Width = w, Height = h, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = Theme.Back, Foreground = Theme.Text, ShowInTaskbar = false, FontFamily = FontFamily,
            };
            win.KeyDown += (s, e) => { if (e.Key == Key.Escape) win.Close(); };
            return win;
        }

        /// <summary>Start, stop or restart a service, after a confirm for stop and restart.</summary>
        async Task<bool> ServiceAction(string action, string unit, Window owner = null)
        {
            string srv = server;
            if (!UnitName.IsMatch(unit ?? "") || (action != "start" && action != "stop" && action != "restart")) return false;
            if (action == "stop" && NoStop.Contains(unit))
            {
                MessageBox.Show(owner ?? this, unit + " can't be stopped from the app: it would cut off the connection to the server.", "ServerPerf");
                return false;
            }
            if (action == "stop" && !Confirm(unit + "\n\nStop this service on " + srv + "? Whatever it provides stops until it is started again.", "Stop service", owner))
                return false;
            if (action == "restart" && !Confirm(unit + "\n\nRestart this service on " + srv + "?", "Restart service", owner))
                return false;
            string doing = action == "start" ? "Starting" : action == "stop" ? "Stopping" : "Restarting";
            svcNotes[unit] = Tuple.Create(doing + " ...", Theme.Yellow, DateTime.MaxValue);
            var res = await Admin(srv, "service-" + action + " " + unit);
            bool ok = IsOk(res);
            string msg = Json.Str(res, "message") ?? "no answer";
            svcNotes[unit] = Tuple.Create(msg, ok ? Theme.Green : Theme.Red, DateTime.Now.AddSeconds(ok ? 20 : 90));
            if (!ok && owner != null) MessageBox.Show(owner, msg, "ServerPerf - " + unit);
            return ok;
        }

        /// <summary>Buttons and the latest note for a failed service on the Services and updates card.</summary>
        UIElement FailedServiceButtons(string unit)
        {
            var row = new WrapPanel { Margin = new Thickness(28, 2, 0, 6) };
            Tuple<string, Color, DateTime> note;
            bool busy = svcNotes.TryGetValue(unit, out note) && note.Item3 == DateTime.MaxValue;
            var restart = SmallButton("Restart", "Restart " + unit + " on the server");
            restart.IsEnabled = !busy;
            restart.Click += async (s, e) => await ServiceAction("restart", unit);
            row.Children.Add(restart);
            var logs = SmallButton("Logs", "Recent log lines for " + unit);
            logs.Click += (s, e) => ShowLogs(unit);
            row.Children.Add(logs);
            if (note == null || (note.Item3 != DateTime.MaxValue && note.Item3 < DateTime.Now)) return row;
            var sp = new StackPanel();
            sp.Children.Add(row);
            var t = Text(note.Item1, 12, Theme.B(note.Item2));
            t.TextWrapping = TextWrapping.Wrap;
            t.Margin = new Thickness(28, 0, 0, 6);
            sp.Children.Add(t);
            return sp;
        }

        /// <summary>A window with the last lines of one unit's journal, with Refresh and Copy.</summary>
        void ShowLogs(string unit)
        {
            if (!UnitName.IsMatch(unit ?? "")) return;
            string srv = server;
            var win = ToolWindow("Logs - " + unit + " on " + srv, 980, 620);
            var dock = new DockPanel { Margin = new Thickness(14) };
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var status = Text("Loading ...", 13, Theme.Dim);
            status.VerticalAlignment = VerticalAlignment.Center;
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var refresh = SmallButton("Refresh");
            var more = SmallButton("Show 1000 lines");
            var copy = SmallButton("Copy");
            buttons.Children.Add(refresh);
            buttons.Children.Add(more);
            buttons.Children.Add(copy);
            DockPanel.SetDock(buttons, Dock.Right);
            bar.Children.Add(buttons);
            bar.Children.Add(status);
            DockPanel.SetDock(bar, Dock.Top);
            dock.Children.Add(bar);
            var box = new TextBox
            {
                IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12.5, TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge, Padding = new Thickness(8),
            };
            dock.Children.Add(box);
            win.Content = dock;
            int lines = 200;
            Func<Task> load = async () =>
            {
                refresh.IsEnabled = more.IsEnabled = false;
                status.Text = "Loading ...";
                var res = await Admin(srv, "logs " + unit + " " + lines);
                refresh.IsEnabled = more.IsEnabled = true;
                if (!IsOk(res))
                {
                    status.Text = Json.Str(res, "message") ?? "no answer";
                    status.Foreground = Theme.B(Theme.Red);
                    return;
                }
                var l = Json.Arr(res, "lines").OfType<string>().ToArray();
                box.Text = string.Join(Environment.NewLine, l);
                box.ScrollToEnd();
                status.Foreground = Theme.Dim;
                status.Text = l.Length + " lines, newest at the bottom (" + DateTime.Now.ToString("HH:mm:ss") + ")";
            };
            refresh.Click += async (s, e) => await load();
            more.Click += async (s, e) => { lines = 1000; await load(); };
            copy.Click += (s, e) => { try { Clipboard.SetText(box.Text ?? ""); } catch (Exception) { } };
            win.Show();
            var _ = load();
        }

        /// <summary>Every service on the server, with a filter and Start / Stop / Restart / Logs.</summary>
        void ShowServices()
        {
            string srv = server;
            var win = ToolWindow("Services on " + srv, 1000, 720);
            var dock = new DockPanel { Margin = new Thickness(14) };
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
            var filter = new TextBox { Width = 260, ToolTip = "Filter by name or description" };
            var onlyRunning = new CheckBox { Content = "Running only", Foreground = Theme.Text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
            var onlyFailed = new CheckBox { Content = "Failed only", Foreground = Theme.Text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
            var refresh = SmallButton("Refresh");
            var status = Text("Loading ...", 13, Theme.Dim);
            status.VerticalAlignment = VerticalAlignment.Center;
            status.Margin = new Thickness(14, 0, 0, 0);
            var left = new StackPanel { Orientation = Orientation.Horizontal };
            left.Children.Add(Text("Filter", 13, Theme.Dim));
            ((TextBlock)left.Children[0]).VerticalAlignment = VerticalAlignment.Center;
            ((TextBlock)left.Children[0]).Margin = new Thickness(0, 0, 8, 0);
            left.Children.Add(filter);
            left.Children.Add(onlyRunning);
            left.Children.Add(onlyFailed);
            left.Children.Add(status);
            DockPanel.SetDock(refresh, Dock.Right);
            bar.Children.Add(refresh);
            bar.Children.Add(left);
            DockPanel.SetDock(bar, Dock.Top);
            dock.Children.Add(bar);
            var list = new StackPanel();
            var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            dock.Children.Add(scroll);
            win.Content = dock;

            object[] services = new object[0];
            bool controls = true;
            Action draw = null;
            Func<Task> load = null;
            draw = () =>
            {
                list.Children.Clear();
                string f = (filter.Text ?? "").Trim();
                int shown = 0;
                foreach (var sv in services)
                {
                    string unit = Json.Str(sv, "unit") ?? "", active = Json.Str(sv, "active") ?? "", sub = Json.Str(sv, "sub") ?? "",
                        desc = Json.Str(sv, "description") ?? "", load_ = Json.Str(sv, "load") ?? "";
                    if (f.Length > 0 && unit.IndexOf(f, StringComparison.OrdinalIgnoreCase) < 0 && desc.IndexOf(f, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    if (onlyRunning.IsChecked == true && active != "active") continue;
                    if (onlyFailed.IsChecked == true && active != "failed") continue;
                    if (++shown > 400) break;
                    Color c = active == "failed" ? Theme.Red : active == "active" ? Theme.Green : active.EndsWith("ing") ? Theme.Yellow : Color.FromRgb(0x8b, 0x93, 0x9e);
                    var row = new Grid { Margin = new Thickness(0, 0, 0, 2), Background = Brushes.Transparent };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var name = Text(unit, 13, Theme.Title);
                    name.TextTrimming = TextTrimming.CharacterEllipsis;
                    name.ToolTip = unit;
                    var state = Text(load_ == "loaded" ? active + " (" + sub + ")" : load_, 13, Theme.B(c));
                    var d = Text(desc, 12.5, Theme.Dim);
                    d.TextTrimming = TextTrimming.CharacterEllipsis;
                    d.ToolTip = desc;
                    foreach (var t in new[] { name, state, d }) { t.VerticalAlignment = VerticalAlignment.Center; t.Margin = new Thickness(0, 0, 10, 0); }
                    Grid.SetColumn(state, 1);
                    Grid.SetColumn(d, 2);
                    row.Children.Add(name);
                    row.Children.Add(state);
                    row.Children.Add(d);
                    var btns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
                    Grid.SetColumn(btns, 3);
                    Action<string, string> add = (label, action) =>
                    {
                        var b = SmallButton(label);
                        b.IsEnabled = controls;
                        b.Click += async (s, e) =>
                        {
                            b.IsEnabled = false;
                            status.Text = label + " " + unit + " ...";
                            bool ok = await ServiceAction(action, unit, win);
                            Tuple<string, Color, DateTime> n;
                            status.Text = svcNotes.TryGetValue(unit, out n) ? n.Item1 : "";
                            status.Foreground = Theme.B(ok ? Theme.Green : Theme.Red);
                            await load();
                        };
                        btns.Children.Add(b);
                    };
                    if (load_ == "loaded")
                    {
                        if (active == "active") { add("Restart", "restart"); if (!NoStop.Contains(unit)) add("Stop", "stop"); }
                        else add("Start", "start");
                    }
                    var lg = SmallButton("Logs");
                    lg.Click += (s, e) => ShowLogs(unit);
                    btns.Children.Add(lg);
                    row.Children.Add(btns);
                    list.Children.Add(row);
                }
                if (shown == 0) list.Children.Add(Text(services.Length == 0 ? "" : "Nothing matches.", 13, Theme.Dim));
            };
            load = async () =>
            {
                refresh.IsEnabled = false;
                try
                {
                    var res = Json.Parse(await Ssh.RunJson(srv, Config.Python + " " + Config.RemoteScript + " --services"));
                    services = Json.Arr(res, "services")
                        .OrderBy(x => Json.Str(x, "active") == "failed" ? 0 : 1).ThenBy(x => Json.Str(x, "unit")).ToArray();
                    controls = !(Json.Get(res, "controls") is bool) || (bool)Json.Get(res, "controls");
                    if (Json.Str(res, "error") != null) throw new Exception(Json.Str(res, "error"));
                    if (status.Foreground == Theme.Dim || status.Text.StartsWith("Loading"))
                    {
                        status.Foreground = Theme.Dim;
                        status.Text = services.Length + " services" + (controls ? "" : ". Controls are off until you run the server update command.");
                    }
                }
                catch (Exception e)
                {
                    string m = e.Message.Contains("unrecognized arguments") ? "The server script is too old for this. Run the server update command." : e.Message;
                    status.Text = m;
                    status.Foreground = Theme.B(Theme.Red);
                }
                refresh.IsEnabled = true;
                draw();
            };
            filter.TextChanged += (s, e) => draw();
            onlyRunning.Checked += (s, e) => draw();
            onlyRunning.Unchecked += (s, e) => draw();
            onlyFailed.Checked += (s, e) => draw();
            onlyFailed.Unchecked += (s, e) => draw();
            refresh.Click += async (s, e) => { status.Foreground = Theme.Dim; status.Text = "Loading ..."; await load(); };
            win.Show();
            filter.Focus();
            var _ = load();
        }
    }
}
