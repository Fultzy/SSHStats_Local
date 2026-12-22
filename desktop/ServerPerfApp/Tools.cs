using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ServerPerf
{
    /// <summary>The Server tools window: everything the app can use on the server, grouped by
    /// topic, with the choices that fit this machine and an Install button for each.
    /// Installs run through the root helper (serverperf-admin install-tool ID).</summary>
    partial class MainWindow
    {
        Window toolsWindow;
        readonly HashSet<string> toolsOffered = new HashSet<string>();

        internal const string ServerUpdateCmd = "ssh -t {0} \"curl -fsSL https://raw.githubusercontent.com/Fultzy/SSHStats_Local/main/server/install.sh | bash\"";

        static async Task<Dictionary<string, object>> LoadTools(string srv)
        {
            return Json.Parse(await Ssh.RunJson(srv, Config.Python + " " + Config.RemoteScript + " --tools"));
        }

        /// <summary>Names of the tools worth offering: ones that fit this machine and aren't there yet,
        /// plus "a VM or container manager" when there is none at all.</summary>
        static List<string> MissingTools(Dictionary<string, object> tools)
        {
            var missing = new List<string>();
            foreach (var t in Json.Arr(tools, "topics"))
            {
                var opts = Json.Arr(t, "options");
                bool any = opts.Any(o => Flag(o, "installed"));
                if (Json.Str(t, "id") == "instances")
                {
                    if (!any) missing.Add("a VM or container manager (" + string.Join(", ", opts.Select(o => Json.Str(o, "name"))) + ")");
                    continue;
                }
                if (any) continue;
                var fit = opts.FirstOrDefault(o => Flag(o, "fits") && Flag(o, "can_install"));
                if (fit != null) missing.Add(Json.Str(fit, "name"));
            }
            return missing;
        }

        static bool Flag(object o, string key)
        {
            return Json.Get(o, key) is bool && (bool)Json.Get(o, key);
        }

        /// <summary>Once per server per run: if tools are missing, ask whether to set them up.</summary>
        async void MaybeOfferTools(string srv)
        {
            if (string.IsNullOrEmpty(srv) || toolsOffered.Contains(srv) || !IsVisible || WindowState == WindowState.Minimized) return;
            toolsOffered.Add(srv);
            if (settings.ToolsNoAsk.Contains(srv)) return;
            Dictionary<string, object> tools;
            try { tools = await LoadTools(srv); }
            catch (Exception) { return; }          // older server script: nothing to offer
            if (tools == null || srv != server || toolsWindow != null) return;
            var missing = MissingTools(tools);
            if (missing.Count == 0) return;
            int pick = DarkWindow.Ask(this, "ServerPerf can show more on " + srv + " with a few tools that aren't installed there:\n\n  • "
                + string.Join("\n  • ", missing) + "\n\nOpen Server tools to pick and install them? Nothing is installed without asking first.",
                "ServerPerf - Server tools", "Show me", "Don't ask again", "Not now");
            if (pick == 0) ShowTools();
            else if (pick == 1) { settings.ToolsNoAsk.Add(srv); settings.Save(); }
        }

        void ShowTools()
        {
            if (toolsWindow != null) { toolsWindow.Activate(); return; }
            string srv = server;
            if (string.IsNullOrEmpty(srv)) return;
            var win = ToolWindow("Server tools on " + srv, 900, 760);
            toolsWindow = win;
            bool running = false, failed = false;

            var dock = new DockPanel { Margin = new Thickness(14) };
            var status = Text("Checking what's on the server ...", 14, Theme.Text, FontWeights.SemiBold);
            status.TextWrapping = TextWrapping.Wrap;
            status.Margin = new Thickness(0, 0, 0, 10);
            DockPanel.SetDock(status, Dock.Top);
            dock.Children.Add(status);

            var log = new TextBox
            {
                IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12, TextWrapping = TextWrapping.NoWrap, Height = 170,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge, Padding = new Thickness(8),
                Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed,
            };
            DockPanel.SetDock(log, Dock.Bottom);
            dock.Children.Add(log);

            var list = new StackPanel();
            dock.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            win.Content = dock;

            Func<Task> refresh = null;

            Action<object> install = async o =>
            {
                string id = Json.Str(o, "id"), name = Json.Str(o, "name");
                string note = Json.Str(o, "note");
                if (!Confirm("Install " + name + " on " + srv + "?\n\n" + Json.Str(o, "desc") + (string.IsNullOrEmpty(note) ? "" : "\n\n" + note)
                    + "\n\nIf you close this window, the install keeps going on the server.", "Install " + name, win, "Install"))
                    return;
                running = true;
                foreach (var b in FindButtons(list)) b.IsEnabled = false;
                status.Text = "Installing " + name + " ...";
                status.Foreground = Theme.Text;
                log.Visibility = Visibility.Visible;
                log.Clear();
                Dictionary<string, object> res;
                try
                {
                    string json = await Ssh.RunLines(srv, AdminCmd + "install-tool " + id, line => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (log.LineCount > 5000) log.Text = log.Text.Substring(log.Text.Length / 2);
                        log.AppendText(line + Environment.NewLine);
                        log.ScrollToEnd();
                    })));
                    res = Json.Parse(json);
                }
                catch (Exception ex)
                {
                    string m = ex.Message.Contains("tool must be one of") || ex.Message.Contains("unknown action")
                        ? "The server helper is too old for this. Run the server update command first:\n" + string.Format(ServerUpdateCmd, srv)
                        : AdminError(ex.Message, srv);
                    res = new Dictionary<string, object> { { "ok", false }, { "message", m } };
                }
                running = false;
                bool ok = IsOk(res);
                failed = !ok;
                status.Text = (ok ? "Done: " : "") + (Json.Str(res, "message") ?? "no answer");
                status.Foreground = Theme.B(ok ? Theme.Green : Theme.Red);
                await refresh();
                if (ok && Flag(res, "reboot_required") && Confirm(srv + " needs a restart to finish.\n\nRestart it now? It goes down in 1 minute, "
                    + "and everything on it (VMs and containers too) stops until it is back.", "Restart needed", win, "Restart now"))
                {
                    var r = await Admin(srv, "reboot");
                    status.Text = IsOk(r) ? "Restarting in 1 minute. The app reconnects by itself once the server is back." : Json.Str(r, "message");
                }
                else if (ok && srv == server && (id == "incus" || id == "lxd" || id == "docker" || id == "podman"))
                    Connect();   // a new session picks up the new group
            };

            refresh = async () =>
            {
                Dictionary<string, object> tools;
                try { tools = await LoadTools(srv); }
                catch (Exception e)
                {
                    status.Text = e.Message.Contains("unrecognized arguments")
                        ? "The server script is too old for this. Run this in PowerShell, then open Server tools again:" : e.Message;
                    status.Foreground = Theme.B(Theme.Red);
                    failed = true;
                    if (e.Message.Contains("unrecognized arguments")) list.Children.Add(CommandBox(string.Format(ServerUpdateCmd, srv)));
                    return;
                }
                list.Children.Clear();
                if (!running && !failed && !status.Text.StartsWith("Done"))
                {
                    var missing = MissingTools(tools);
                    status.Text = missing.Count == 0 ? "Everything that fits this server is installed." : "Pick what you want. Each install asks first.";
                }
                if (!Flag(tools, "helper"))
                {
                    var warn = Text("Installing needs the ServerPerf helper, which isn't set up on " + srv + ". Run this in PowerShell first:", 13, Theme.B(Theme.Yellow));
                    warn.TextWrapping = TextWrapping.Wrap;
                    list.Children.Add(warn);
                    list.Children.Add(CommandBox(string.Format(ServerUpdateCmd, srv)));
                }
                foreach (var t in Json.Arr(tools, "topics"))
                {
                    var head = Text(Json.Str(t, "title"), 17, Theme.Title, FontWeights.SemiBold);
                    head.Margin = new Thickness(0, 14, 0, 2);
                    list.Children.Add(head);
                    var sub = Text(Json.Str(t, "desc"), 12.5, Theme.Dim);
                    sub.TextWrapping = TextWrapping.Wrap;
                    sub.Margin = new Thickness(0, 0, 0, 6);
                    list.Children.Add(sub);
                    foreach (var o in Json.Arr(t, "options")) list.Children.Add(ToolRow(o, install, Flag(tools, "helper"), win));
                }
            };

            win.Closing += (s, e) =>
            {
                if (running && !Confirm("The install keeps going on the server; you just won't see the progress here.\n\nClose anyway?", "Install running", win, "Close"))
                    e.Cancel = true;
            };
            win.Closed += (s, e) => toolsWindow = null;
            win.Show();
            var _ = refresh();
        }

        static IEnumerable<Button> FindButtons(DependencyObject root)
        {
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int k = 0; k < n; k++)
            {
                var c = VisualTreeHelper.GetChild(root, k);
                var b = c as Button;
                if (b != null) yield return b;
                foreach (var x in FindButtons(c)) yield return x;
            }
        }

        static TextBox CommandBox(string cmd)
        {
            return new TextBox
            {
                Text = cmd, IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
                Background = Theme.ChartBack, Foreground = Theme.Text, BorderBrush = Theme.CardEdge, Padding = new Thickness(8), Margin = new Thickness(0, 6, 0, 6),
            };
        }

        Border ToolRow(object o, Action<object> install, bool helper, Window win)
        {
            bool installed = Flag(o, "installed"), fits = Flag(o, "fits"), can = Flag(o, "can_install");
            string how = Json.Str(o, "how"), why = Json.Str(o, "why"), note = Json.Str(o, "note");

            var row = new DockPanel();
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            DockPanel.SetDock(right, Dock.Right);
            if (installed)
                right.Children.Add(Badge("Installed", Theme.Green));
            else if (!fits)
                right.Children.Add(Text(string.IsNullOrEmpty(why) ? "Doesn't fit this server" : why, 12, Theme.Dim));
            else if (how == "manual")
            {
                var b = SmallButton("How to install", "Show the steps");
                b.Click += (s, e) => Tell(note ?? "", Json.Str(o, "name"), win);
                right.Children.Add(b);
            }
            else
            {
                var b = SmallButton("Install", can ? "Install " + Json.Str(o, "name") + " on the server" : "This server has no " + how + " to install it with");
                b.Tag = "on";
                b.IsEnabled = can && helper;
                ToolTipService.SetShowOnDisabled(b, true);
                b.Click += (s, e) => install(o);
                right.Children.Add(b);
            }
            row.Children.Add(right);

            var left = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
            left.Children.Add(Text(Json.Str(o, "name"), 14.5, installed || fits ? Theme.Text : Theme.Dim, FontWeights.SemiBold));
            var d = Text(Json.Str(o, "desc"), 12.5, Theme.Title);
            d.TextWrapping = TextWrapping.Wrap;
            d.Margin = new Thickness(0, 3, 0, 0);
            left.Children.Add(d);
            if (!installed && fits && !string.IsNullOrEmpty(note) && how != "manual")
            {
                var n = Text(note, 12, Theme.Dim);
                n.TextWrapping = TextWrapping.Wrap;
                n.Margin = new Thickness(0, 3, 0, 0);
                left.Children.Add(n);
            }
            row.Children.Add(left);
            var card = Card(row, new Thickness(14, 10, 14, 10));
            card.Margin = new Thickness(0, 0, 0, 8);
            if (!installed && !fits) card.Opacity = 0.65;
            return card;
        }
    }
}
